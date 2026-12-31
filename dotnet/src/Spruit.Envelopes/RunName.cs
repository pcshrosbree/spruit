using System.Globalization;

namespace Spruit.Envelopes;

/// <summary>
/// The name of a run: 128 bits, which the sender is to draw at random. A run is one stretch of numbers, from 1, that one sender gave the
/// events of one partition.
/// </summary>
/// <remarks>It names a run, and proves nothing about who sent the event.</remarks>
public readonly struct RunName : IEquatable<RunName>
{
    /// <summary>Eight 16-bit characters hold all 128 bits of the name.</summary>
    private const int HashedChars = 8;

    private readonly UInt128 _bits;

    internal RunName(UInt128 bits) => _bits = bits;

    /// <summary>The name as a number. Its highest bits are the first digits.</summary>
    internal UInt128 Bits => _bits;

    /// <inheritdoc/>
    public bool Equals(RunName other) => _bits == other._bits;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RunName other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        // A stranger can choose the names, so they are hashed as text, with a key that is new in each process.
        Span<char> chars = stackalloc char[HashedChars];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = (char)(ushort)(_bits >> (16 * i));
        }
        return string.GetHashCode(chars, StringComparison.Ordinal);
    }

    /// <summary>Whether two names are the same.</summary>
    /// <param name="left">One name.</param>
    /// <param name="right">The other name.</param>
    /// <returns>Whether they are.</returns>
    public static bool operator ==(RunName left, RunName right) => left.Equals(right);

    /// <summary>Whether two names are not the same.</summary>
    /// <param name="left">One name.</param>
    /// <param name="right">The other name.</param>
    /// <returns>Whether they are not.</returns>
    public static bool operator !=(RunName left, RunName right) => !left.Equals(right);

    /// <summary>The name as it stands in the event: 32 hexadecimal digits, in small letters.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => _bits.ToString("x32", CultureInfo.InvariantCulture);
}
