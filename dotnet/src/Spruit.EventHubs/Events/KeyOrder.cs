using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Events;

/// <summary>
/// Puts the entries of a map in the order of their keys, so that repeated keys are side by side. For one caller at a time.
/// </summary>
/// <remarks>
/// It is a heapsort, whose work grows little faster than the map does, whatever the keys are: a sender chooses them. The
/// sorts of the runtime call the comparison through an interface or a delegate, which a hot path must not do.
/// </remarks>
internal sealed class KeyOrder
{
    /// <summary>Used again for each map. It holds no value of an event.</summary>
    private int[] _order = [];

    /// <summary>The indexes of the entries, in the order of their keys. Valid until the next call.</summary>
    public ReadOnlySpan<int> Of(scoped ReadOnlySpan<StoredProperty> entries)
    {
        if (_order.Length < entries.Length)
        {
            // At least twice as long, so that maps that grow little by little don't need a new array each.
            int doubled = (int)Math.Min(2L * _order.Length, Array.MaxLength);
            _order = new int[Math.Max(entries.Length, doubled)];
        }
        Span<int> order = _order.AsSpan(0, entries.Length);
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }
        Sort(entries, order);
        return order;
    }

    /// <summary>Gives the memory back. The order that came last is no longer valid.</summary>
    public void Release() => _order = [];

    private static void Sort(ReadOnlySpan<StoredProperty> entries, Span<int> order)
    {
        for (int root = (order.Length / 2) - 1; root >= 0; root--)
        {
            SiftDown(entries, order, root);
        }
        for (int last = order.Length - 1; last > 0; last--)
        {
            (order[0], order[last]) = (order[last], order[0]);
            SiftDown(entries, order[..last], 0);
        }
    }

    /// <summary>Moves the entry at <paramref name="root"/> down until no entry below it has a greater key.</summary>
    private static void SiftDown(ReadOnlySpan<StoredProperty> entries, Span<int> heap, int root)
    {
        int moving = heap[root];
        string key = entries[moving].Key;
        while (root < heap.Length / 2)
        {
            int child = (2 * root) + 1;
            if (child + 1 < heap.Length && IsLess(entries[heap[child]].Key, entries[heap[child + 1]].Key))
            {
                child++;
            }
            if (!IsLess(key, entries[heap[child]].Key))
            {
                break;
            }
            heap[root] = heap[child];
            root = child;
        }
        heap[root] = moving;
    }

    private static bool IsLess(string left, string right) => string.CompareOrdinal(left, right) < 0;
}
