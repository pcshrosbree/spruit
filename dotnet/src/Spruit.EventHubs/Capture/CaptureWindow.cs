using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// The bytes of a file that are there now. The decoder brings none itself: it says up to where it needs them, and whoever
/// drives it brings them and asks again (CAP-35).
/// </summary>
/// <param name="Bytes">What is there. It belongs to whoever drives the decoder, who keeps it as it is during a call.</param>
/// <param name="Start">Where it starts in the file.</param>
/// <param name="FileLength">The length of the file, which can be more than a span can hold.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CaptureWindow(ReadOnlyMemory<byte> Bytes, long Start, long FileLength)
{
    /// <summary>A file whose bytes are all there.</summary>
    public static CaptureWindow Whole(ReadOnlyMemory<byte> file) => new(file, 0, file.Length);
}
