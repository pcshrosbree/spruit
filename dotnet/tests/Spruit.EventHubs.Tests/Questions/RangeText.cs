using System.Security;
using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>Answers of a hub over HTTPS, with made-up names, in the form that a hub gives them.</summary>
internal static class RangeText
{
    /// <summary>The address in <see cref="Answer"/>.</summary>
    public const string Id =
        "sb://example.servicebus.windows.net/orders/consumergroups/$Default/partitions/0?timeout=60&api-version=2015-01";

    /// <summary>What <see cref="Answer"/> and <see cref="Never"/> are answers to.</summary>
    public static RangeQuestion Question { get; } = new("example.servicebus.windows.net", "orders", "$Default", "0");

    /// <summary>A partition with sixty events.</summary>
    public static string Answer { get; } = Body("0", "59", "76304", "2026-12-25T17:45:43.54Z");

    /// <summary>A partition that never had an event.</summary>
    public static string Never { get; } = Body("-1", "-1", "-1", "0001-01-01T00:00:00Z");

    /// <summary>An answer with these four values.</summary>
    public static string Body(string oldest, string newest, string offset, string time) => $"""
        <entry xmlns="http://www.w3.org/2005/Atom"><id>{SecurityElement.Escape(Id)}</id>
        <title type="text">0</title><published>2026-12-25T17:00:00Z</published><updated>2026-12-25T17:00:00Z</updated>
        <link rel="self" href="{SecurityElement.Escape(Id)}"/><content type="application/xml">
        <PartitionDescription xmlns="http://schemas.microsoft.com/netservices/2010/10/servicebus/connect">
        <SizeInBytes>76400</SizeInBytes><BeginSequenceNumber>{oldest}</BeginSequenceNumber>
        <EndSequenceNumber>{newest}</EndSequenceNumber><IncomingBytesPerSecond>0</IncomingBytesPerSecond>
        <LastEnqueuedOffset>{SecurityElement.Escape(offset)}</LastEnqueuedOffset>
        <LastEnqueuedTimeUtc>{time}</LastEnqueuedTimeUtc>
        </PartitionDescription></content></entry>
        """;
}
