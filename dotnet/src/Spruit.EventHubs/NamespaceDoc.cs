namespace Spruit.EventHubs;

/// <summary>
/// The Event Hubs connector: a per-partition hybrid reader that reads old events from Capture blobs
/// and recent ones over AMQP, moves between the two, proves continuity at each seam, and reports any
/// gap it cannot prove away.
/// </summary>
/// <remarks>
/// This type exists only to carry the namespace's documentation, and holds no members.
/// </remarks>
internal static class NamespaceDoc { }
