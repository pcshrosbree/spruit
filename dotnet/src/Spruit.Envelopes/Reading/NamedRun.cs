using System.Runtime.InteropServices;

namespace Spruit.Envelopes.Reading;

/// <summary>An earlier run as a statement names it (ENV-4).</summary>
/// <param name="Run">The run's name.</param>
/// <param name="Confirmed">The number up to which it was confirmed.</param>
/// <param name="Last">The last number that was used.</param>
/// <param name="UncertainCount">How many uncertain ranges it has. They stand in the buffer that the reader was given.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct NamedRun(RunName Run, long Confirmed, long Last, int UncertainCount);
