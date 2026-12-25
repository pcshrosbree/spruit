namespace Spruit.EventHubs.Capture;

/// <summary>
/// One array for the pieces of all events of a block, such as their system properties. It is used again for the next block, so
/// that a piece costs no allocation once the array has grown. For one caller at a time.
/// </summary>
internal sealed class PieceBuffer<T>
    where T : struct
{
    private T[] _items = [];

    /// <summary>Where the piece starts that is not ended yet.</summary>
    private int _start;
    private int _end;

    /// <summary>Adds to the piece that is not ended yet.</summary>
    public void Add(scoped ReadOnlySpan<T> items)
    {
        // All of it comes from one block's data, which is one array: the sum cannot overflow.
        int end = _end + items.Length;
        if (end > _items.Length)
        {
            // A new array, so that the pieces given out before stay as they are in the old one.
            T[] old = _items;
            int doubled = (int)Math.Min(2L * old.Length, Array.MaxLength);
            Array.Resize(ref _items, Math.Max(end, doubled));
            // An earlier piece can keep the old array in memory. What is not ended yet, and may be dropped, must not stay with it.
            old.AsSpan(_start, _end - _start).Clear();
        }
        items.CopyTo(_items.AsSpan(_end));
        _end = end;
    }

    /// <summary>Ends the piece and starts the next one. What it gives is valid until <see cref="Clear"/>.</summary>
    public ReadOnlyMemory<T> End()
    {
        ReadOnlyMemory<T> all = _items;
        ReadOnlyMemory<T> piece = all[_start.._end];
        _start = _end;
        return piece;
    }

    /// <summary>Forgets the piece that is not ended yet.</summary>
    public void Drop() => ForgetFrom(_start);

    /// <summary>Forgets all pieces.</summary>
    public void Clear() => ForgetFrom(0);

    /// <summary>The array must not keep in memory what the items held.</summary>
    private void ForgetFrom(int start)
    {
        _items.AsSpan(start, _end - start).Clear();
        _start = start;
        _end = start;
    }
}
