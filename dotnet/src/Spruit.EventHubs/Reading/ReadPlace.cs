using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>Where a read of a partition stands, so that it can go on with files that come later.</summary>
/// <param name="Last">The last event that the program has had. The next one is compared with it.</param>
/// <param name="MergeTime">Its merge time: the greatest enqueued time so far, its own included (MERGE-2). Null if the read begins behind an event that the program has not had.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ReadPlace(EventPosition Last, DateTimeOffset? MergeTime);
