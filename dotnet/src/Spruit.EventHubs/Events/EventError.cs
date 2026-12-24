using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>An event that stops the read. It says where the event is, and nothing of its contents.</summary>
/// <param name="Fault">What is wrong with it.</param>
/// <param name="Place">The event's place in its block, from 0.</param>
/// <param name="SequenceNumber">The event's sequence number.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EventError(EventFault Fault, int Place, long SequenceNumber);
