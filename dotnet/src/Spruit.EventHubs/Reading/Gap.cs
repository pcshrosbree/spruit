using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Events may be missing between two files that follow each other: <c>archive-continuity-unproven</c> (decision 0071).
/// </summary>
/// <param name="LastKnown">The last event of the earlier file.</param>
/// <param name="NextFound">
/// The first event of the later file. Null if its time cannot be used; the error for it then follows.
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct Gap(EventPosition LastKnown, EventPosition? NextFound);
