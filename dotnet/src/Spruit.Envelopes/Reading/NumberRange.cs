using System.Runtime.InteropServices;

namespace Spruit.Envelopes.Reading;

/// <summary>
/// The numbers from the first to the last, both included. Strangers choose them, and one range can have nine quintillion, so nobody goes through
/// them one by one.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct NumberRange(long From, long To);
