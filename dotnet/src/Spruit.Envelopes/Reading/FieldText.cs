using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace Spruit.Envelopes.Reading;

/// <summary>The value of a field: a string, or bytes that may be UTF-8. It is never copied as a whole, however long it is (ENV-6).</summary>
internal readonly struct FieldText
{
    private readonly string? _text;
    private readonly ReadOnlyMemory<byte> _bytes;

    internal FieldText(string text) => _text = text;

    internal FieldText(ReadOnlyMemory<byte> bytes) => _bytes = bytes;

    /// <summary>
    /// Counts the bytes of the value in UTF-8. A string with half of a surrogate pair, and bytes that are not UTF-8, are no text (ENV-2).
    /// </summary>
    /// <returns>Whether it is a text.</returns>
    internal bool TryCountBytes(out long count)
    {
        count = 0;
        if (_text is null)
        {
            count = _bytes.Length;
            return Utf8.IsValid(_bytes.Span);
        }
        Span<byte> piece = stackalloc byte[Crc32C.PieceSize];
        ReadOnlySpan<char> rest = _text;
        while (!rest.IsEmpty)
        {
            if (
                Utf8.FromUtf16(rest, piece, out int read, out int written, replaceInvalidSequences: false)
                is OperationStatus.InvalidData
            )
            {
                return false;
            }
            count += written;
            rest = rest[read..];
        }
        return true;
    }

    /// <summary>Takes the value's bytes in UTF-8 into a check value. The value has to be a text.</summary>
    internal void AppendTo(ref Crc32C crc)
    {
        if (_text is null)
        {
            crc.Append(_bytes.Span);
            return;
        }
        Span<byte> piece = stackalloc byte[Crc32C.PieceSize];
        ReadOnlySpan<char> rest = _text;
        while (!rest.IsEmpty)
        {
            _ = Utf8.FromUtf16(rest, piece, out int read, out int written);
            crc.Append(piece[..written]);
            rest = rest[read..];
        }
    }

    /// <summary>Whether the value is exactly this ASCII text.</summary>
    internal bool Is(string ascii) =>
        _text is null ? Ascii.Equals(_bytes.Span, ascii) : string.Equals(_text, ascii, StringComparison.Ordinal);

    /// <summary>Whether the value begins with this ASCII text.</summary>
    internal bool StartsWith(string ascii) =>
        _text is null
            ? _bytes.Length >= ascii.Length && Ascii.Equals(_bytes.Span[..ascii.Length], ascii)
            : _text.StartsWith(ascii, StringComparison.Ordinal);

    /// <summary>Whether the value names the structured mode of CloudEvents (ENV-3, step 1).</summary>
    internal bool IsStructuredMode() =>
        _text is null ? Forms.IsStructuredMode(_bytes.Span) : Forms.IsStructuredMode(_text.AsSpan());

    /// <summary>Reads a number. Its length has to be looked at before.</summary>
    internal bool TryReadNumber(out long number) =>
        _text is null ? Forms.TryReadDigits(_bytes.Span, out number) : Forms.TryReadDigits(_text.AsSpan(), out number);

    /// <summary>Reads the name of a run.</summary>
    internal bool TryReadRun(out UInt128 run) =>
        _text is null
            ? Forms.TryReadHex(_bytes.Span, Forms.RunBytes, out run)
            : Forms.TryReadHex(_text.AsSpan(), Forms.RunBytes, out run);

    /// <summary>Reads the eight digits behind <c>1-</c>. The value has to begin with that.</summary>
    internal bool TryReadCheckValue(out UInt128 value) =>
        _text is null
            ? Forms.TryReadHex(_bytes.Span[2..], 8, out value)
            : Forms.TryReadHex(_text.AsSpan(2), 8, out value);

    /// <summary>Whether the value says in the right form how earlier runs ended (ENV-4).</summary>
    internal bool SaysHowRunsEnded(UInt128 ownRun) =>
        _text is null ? EndedRuns.IsRight(_bytes.Span, ownRun) : EndedRuns.IsRight(_text.AsSpan(), ownRun);

    /// <summary>Reads the first part of a statement: whether more runs ended than it names (ENV-4).</summary>
    /// <param name="wereMore">Whether there were more.</param>
    /// <param name="position">Where the first run stands, for <see cref="TryReadEndedRun"/>.</param>
    /// <returns>Whether the value is a statement. An empty one isn't.</returns>
    internal bool TryReadStatement(out bool wereMore, out int position) =>
        _text is null
            ? EndedRuns.TryReadStart(_bytes.Span, out wereMore, out position)
            : EndedRuns.TryReadStart(_text.AsSpan(), out wereMore, out position);

    /// <summary>Reads the next run that a statement names.</summary>
    /// <param name="position">Where it stands. It moves on to the one behind it.</param>
    /// <param name="uncertain">Gets the run's uncertain ranges. It has room for <see cref="EndedRuns.MaxRanges"/>.</param>
    /// <param name="run">The run.</param>
    /// <returns>Whether there is one.</returns>
    internal bool TryReadEndedRun(ref int position, Span<NumberRange> uncertain, out NamedRun run) =>
        _text is null
            ? EndedRuns.TryReadRun(_bytes.Span, ref position, uncertain, out run)
            : EndedRuns.TryReadRun(_text.AsSpan(), ref position, uncertain, out run);

    /// <summary>The value as a text. Bytes give a new one at each call.</summary>
    public override string ToString() => _text ?? Encoding.UTF8.GetString(_bytes.Span);
}
