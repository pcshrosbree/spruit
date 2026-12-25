namespace Spruit.EventHubs.Capture;

/// <summary>
/// Memory for the pieces of all events of a block, such as their system properties. The next block uses the last array again,
/// so that a piece costs no allocation once that one has room for all of them. If the blocks need far less of it than it has, it
/// is given back. For one caller at a time.
/// </summary>
internal sealed class PieceBuffer<T>
    where T : struct
{
    /// <summary>
    /// The array always stays if no block has added more items than this. It can have room for up to twice as many. So many of
    /// the largest kind of item take half a megabyte.
    /// </summary>
    public const int AlwaysKept = 16 * 1024;

    private T[] _items = [];
    private SpareRoom _spare = new(AlwaysKept);
    private bool _isTooMuch;

    /// <summary>How many items the block has added, those in earlier arrays included.</summary>
    private long _used;

    /// <summary>Where the piece starts that is not ended yet.</summary>
    private int _start;
    private int _end;

    /// <summary>Adds to the piece that is not ended yet.</summary>
    public void Add(scoped ReadOnlySpan<T> items)
    {
        if (items.Length > _items.Length - _end)
        {
            Grow(items.Length);
        }
        items.CopyTo(_items.AsSpan(_end));
        _end += items.Length;
        _used += items.Length;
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

    /// <summary>To be called once for each block, when all of its pieces are there.</summary>
    public void CountBlock() => _isTooMuch = _spare.IsTooMuchAfter(_used);

    /// <summary>Forgets all pieces. If the last blocks needed far less than there is, the memory is given back.</summary>
    public void Clear()
    {
        if (_isTooMuch)
        {
            Release();
            return;
        }
        ForgetFrom(0);
        _used = 0;
    }

    /// <summary>Forgets all pieces and gives the memory back. Allocates nothing.</summary>
    public void Release()
    {
        ForgetFrom(0);
        _items = [];
        _used = 0;
        _spare.StartAgain();
    }

    /// <summary>
    /// Takes a new array with room for <paramref name="more"/> items. Only the piece that is not ended yet moves to it. The ended
    /// ones keep the old array in memory anyway, so a copy of them would take their room twice.
    /// </summary>
    private void Grow(int more)
    {
        Span<T> open = _items.AsSpan(_start, _end - _start);
        // All of it comes from one block's data, which is one array: the sum cannot overflow.
        int needed = open.Length + more;
        int doubled = (int)Math.Min(2L * _items.Length, Array.MaxLength);
        T[] next = new T[Math.Max(needed, doubled)];
        open.CopyTo(next);
        // What is not ended yet may be dropped, and must not stay with the old array.
        open.Clear();
        _items = next;
        _start = 0;
        _end = open.Length;
    }

    /// <summary>The array must not keep in memory what the items held.</summary>
    private void ForgetFrom(int start)
    {
        _items.AsSpan(start, _end - start).Clear();
        _start = start;
        _end = start;
    }
}
