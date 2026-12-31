using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;

namespace Spruit.EventHubs.Live;

/// <summary>What a receiver asks the hub for: the partition's address, and the filter that says where it begins.</summary>
/// <param name="Address">The partition, below the namespace.</param>
/// <param name="Filter">The condition that each event has to meet.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubSource(string Address, string Filter)
{
    private const string FilterName = "apache.org:selector-filter:string";
    private const ulong FilterCode = 0x0000_468C_0000_0004;

    /// <summary>
    /// What a hub, a consumer group or a partition can have in its name. A slash would lead to another address, and so could a name of dots alone.
    /// </summary>
    private static readonly SearchValues<char> s_nameCharacters = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_$"
    );

    private static readonly SearchValues<char> s_hostCharacters = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-"
    );

    /// <summary>Puts it together from a request. Nothing goes out with a name or a place that could mean something else to the hub.</summary>
    /// <param name="request">The request.</param>
    /// <param name="refusal">Why there is none. Null if there is one.</param>
    public static HubSource Of(ReceiverRequest request, out HubEnding? refusal)
    {
        refusal =
            !IsHost(request.Namespace) ? new HubEnding(HubEndingKind.NotFound, HubStep.Name)
            : !IsName(request.Hub) || !IsName(request.ConsumerGroup) || !IsName(request.Partition)
                ? new HubEnding(HubEndingKind.NotFound, HubStep.OpeningLink)
            : FilterOf(request.Place) is null ? new HubEnding(HubEndingKind.PlaceRefused, HubStep.OpeningLink)
            : null;
        return refusal is null
            ? new HubSource(
                $"{request.Hub}/ConsumerGroups/{request.ConsumerGroup}/Partitions/{request.Partition}",
                FilterOf(request.Place) ?? ""
            )
            : default;
    }

    /// <summary>Whether this can be the host name of a namespace, and nothing else beside it.</summary>
    public static bool IsHost(string name) => IsMadeOf(name, s_hostCharacters);

    /// <summary>Whether this can name a hub, a consumer group or a partition, and leads nowhere else in an address.</summary>
    public static bool IsName(string name) => IsMadeOf(name, s_nameCharacters);

    private static bool IsMadeOf(string name, SearchValues<char> characters) =>
        name.Length > 0 && name[0] != '.' && !name.AsSpan().ContainsAnyExcept(characters);

    /// <summary>The filter for a place. Null if the place can't be put into one.</summary>
    private static string? FilterOf(HubPlace place) =>
        place.Kind switch
        {
            HubPlaceKind.Beginning => Condition("offset", ">", "-1"),
            HubPlaceKind.AtNumber => Condition("sequence-number", ">=", Text(place.Number)),
            HubPlaceKind.AfterNumber => Condition("sequence-number", ">", Text(place.Number)),
            HubPlaceKind.AtOffset when IsOffset(place.Offset) => Condition("offset", ">=", place.Offset),
            HubPlaceKind.AfterOffset when IsOffset(place.Offset) => Condition("offset", ">", place.Offset),
            HubPlaceKind.AfterTime => Condition("enqueued-time", ">", Text(place.Time.ToUnixTimeMilliseconds())),
            _ => null,
        };

    private static string Condition(string what, string comparison, string? value) =>
        $"amqp.annotation.x-opt-{what} {comparison} '{value}'";

    private static string Text(long number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether the hub can be asked for this offset. That is a text of the hub's own. A quotation mark in it would end it early, and the rest would be part of the condition. A word that begins with
    /// <c>@</c> is no offset: the hub takes one for its newest event, whichever that is at the opening. See <see cref="HubPlace"/>. And half of a pair of surrogates can't be written as UTF-8.
    /// </summary>
    public static bool IsOffset(string? offset) =>
        !string.IsNullOrEmpty(offset)
        && offset[0] != '@'
        && !offset.Any(static c => c is '\'' || char.IsControl(c))
        && !HasHalfAPair(offset);

    private static bool HasHalfAPair(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
            {
                continue;
            }
            if (!char.IsSurrogatePair(text, i))
            {
                return true;
            }
            i++;
        }
        return false;
    }

    /// <summary>AMQP lets a kind of value be named by its number or by its symbol.</summary>
    private static bool IsTheFilters(object? descriptor) =>
        descriptor switch
        {
            ulong code => code == FilterCode,
            AmqpSymbol name => string.Equals(name.Value, FilterName, StringComparison.Ordinal),
            _ => false,
        };

    /// <summary>For the library.</summary>
    public Source ToSource()
    {
        FilterSet filters = new();
        filters.Add(FilterName, new DescribedType(FilterCode, Filter));
        return new Source { Address = Address, FilterSet = filters };
    }

    /// <summary>
    /// Whether the hub has confirmed the filter, and no other. By the protocol it names the filters that it applies. Without this one, it could begin somewhere else.
    /// Another one could hold events back. Nobody would hear of either. If the hub names an address, that has to be the one that was asked for.
    /// </summary>
    /// <param name="confirmed">What the hub has sent when it opened the link.</param>
    public bool IsConfirmedBy(Source? confirmed) =>
        (
            confirmed?.Address is not { } address
            || string.Equals(address.ToString(), Address, StringComparison.OrdinalIgnoreCase)
        )
        && confirmed?.FilterSet is { } filters
        && filters.TryGetValue(FilterName, out object? filter)
        && filter is DescribedType { Value: string text } described
        && IsTheFilters(described.Descriptor)
        && string.Equals(text, Filter, StringComparison.Ordinal)
        // By the protocol, an entry whose value is null is as good as none.
        && filters.All(one => one.Value is null || ReferenceEquals(one.Value, filter));
}
