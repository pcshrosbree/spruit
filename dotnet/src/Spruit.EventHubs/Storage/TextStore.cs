using System.Buffers;
using System.Text;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Very many short texts, one behind the other, at one byte for each character. As an object of its own, each would take more memory than its
/// characters do. For ASCII alone.
/// </summary>
internal sealed class TextStore
{
    /// <summary>It grows by so much at a time, so that no text is copied. That is below the size at which .NET keeps an array for long.</summary>
    private const int PieceBytes = 64 * 1024;

    /// <summary>A length is written in groups of so many bits, the lowest first. The bit above them says that another group follows.</summary>
    private const int GroupBits = 7;
    private const int More = 1 << GroupBits;

    private readonly List<byte[]> _pieces = [];
    private long _end;

    /// <summary>Puts a text behind all others.</summary>
    /// <param name="text">It. It can be empty.</param>
    /// <returns>Its place. It is greater than that of every text before.</returns>
    /// <exception cref="ArgumentException">It has a character that is not ASCII.</exception>
    public long Add(ReadOnlySpan<char> text)
    {
        if (!Ascii.IsValid(text))
        {
            throw new ArgumentException("Only ASCII can be kept here.", nameof(text));
        }
        long place = _end;
        int length = text.Length;
        for (; length >= More; length >>= GroupBits)
        {
            Write((byte)(length | More));
        }
        Write((byte)length);
        foreach (char one in text)
        {
            Write((byte)one);
        }
        return place;
    }

    /// <summary>The text at this place.</summary>
    /// <param name="place">What <see cref="Add"/> has given. Afterwards, it is the place of the text that was added next.</param>
    public string Read(ref long place)
    {
        int length = ReadLength(ref place);
        string text = string.Create(length, (Store: this, From: place), static (characters, state) =>
        {
            for (int i = 0; i < characters.Length; i++)
            {
                characters[i] = (char)state.Store.At(state.From + i);
            }
        });
        place += length;
        return text;
    }

    /// <summary>Goes past the text at this place without reading it.</summary>
    public void Skip(ref long place)
    {
        int length = ReadLength(ref place);
        place += length;
    }

    /// <summary>
    /// Compares two texts of digits as numbers. Neither begins with a zero, so a longer one is greater. For any two texts, zero means that they are the same.
    /// </summary>
    /// <param name="one">The place of a text here.</param>
    /// <param name="others">Where the other text is. It can be here too.</param>
    /// <param name="other">Its place there.</param>
    public int CompareNumbers(long one, TextStore others, long other)
    {
        int length = ReadLength(ref one);
        int order = length.CompareTo(others.ReadLength(ref other));
        for (int i = 0; order == 0 && i < length; i++)
        {
            order = At(one + i).CompareTo(others.At(other + i));
        }
        return order;
    }

    private int ReadLength(ref long place)
    {
        int length = 0;
        int shift = 0;
        byte group;
        do
        {
            group = At(place++);
            length |= (group & (More - 1)) << shift;
            shift += GroupBits;
        } while (group >= More);
        return length;
    }

    private byte At(long place) => _pieces[(int)(place / PieceBytes)][place % PieceBytes];

    private void Write(byte one)
    {
        int within = (int)(_end % PieceBytes);
        if (within == 0)
        {
            _pieces.Add(new byte[PieceBytes]);
        }
        _pieces[^1][within] = one;
        _end++;
    }
}
