using System.Runtime.InteropServices;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Checking;

/// <summary>
/// Writes an event as bytes, in the form of CHECK-14. Two events that differ never have the same bytes: each part stands there with its length or its
/// count, and each value with its kind. One object serves many events, one after the other, and keeps the room in which it puts names in order.
/// </summary>
internal sealed class EventForm
{
    private const int LeastRoom = 16;

    /// <summary>The library's sort allocates for a comparer that it gets as an object, and not for this delegate.</summary>
    private static readonly Comparison<OrderedName> s_byName = static (one, other) =>
        NameOrder.Compare(one.Name, other.Name);

    private OrderedName[] _names = [];

    /// <summary>Writes the event if it can be compared (CHECK-11).</summary>
    /// <param name="run">The run of the event.</param>
    /// <param name="number">Its number in the run.</param>
    /// <param name="content">All else that is in the event.</param>
    /// <param name="sink">Gets the bytes. If the event turns out not to be comparable, it has got some of them.</param>
    /// <returns>Whether the event can be compared, and all its bytes were written.</returns>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal bool TryWrite<TSink>(RunName run, long number, in EventContent content, TSink sink)
        where TSink : struct, IFormSink
    {
        if (content.Dropped is not DroppedValues.None)
        {
            return false;
        }
        Span<byte> room = stackalloc byte[FormPieces<TSink>.Size];
        FormPieces<TSink> pieces = new(sink, room);
        pieces.AddRun(run);
        pieces.AddNumber(number);
        pieces.AddByte(content.PartitionKey is null ? (byte)0 : (byte)1);
        if (content.PartitionKey is not null && !pieces.TryAddText(content.PartitionKey))
        {
            return false;
        }
        if (
            !TryAddGroup(ref pieces, content.Fields)
            || !TryAddGroup(ref pieces, content.Properties)
            || !TryAddGroup(ref pieces, content.Annotations)
        )
        {
            return false;
        }
        pieces.AddByte(content.HasBody ? (byte)1 : (byte)0);
        if (content.HasBody)
        {
            pieces.AddBytes(content.Body);
        }
        pieces.Flush();
        return true;
    }

    /// <summary>Adds the count of the values, and then each with its name, in the order of the names.</summary>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    private bool TryAddGroup<TSink>(ref FormPieces<TSink> pieces, ReadOnlySpan<NamedValue> values)
        where TSink : struct, IFormSink
    {
        pieces.AddNumber(values.Length);
        Span<OrderedName> names = InOrder(values);
        bool isComparable = true;
        foreach (OrderedName name in names)
        {
            if (!pieces.TryAddText(name.Name) || !TryAddValue(ref pieces, values[name.Index].Value))
            {
                isComparable = false;
                break;
            }
        }
        // The check keeps no text of an event.
        names.Clear();
        return isComparable;
    }

    private Span<OrderedName> InOrder(ReadOnlySpan<NamedValue> values)
    {
        if (values.Length > _names.Length)
        {
            _names = new OrderedName[Math.Max(LeastRoom, Math.Max(values.Length, 2 * _names.Length))];
        }
        Span<OrderedName> names = _names.AsSpan(0, values.Length);
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = new OrderedName(values[i].Name, i);
        }
        names.Sort(s_byName);
        return names;
    }

    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    private static bool TryAddValue<TSink>(ref FormPieces<TSink> pieces, in ContentValue value)
        where TSink : struct, IFormSink
    {
        pieces.AddByte((byte)value.Kind);
        switch (value.Kind)
        {
            case ContentKind.Null:
                return true;
            case ContentKind.Text when value.Text is not null:
                return pieces.TryAddText(value.Text);
            case ContentKind.Long:
            case ContentKind.Double:
                pieces.AddNumber(value.Number);
                return true;
            case ContentKind.Bytes:
                pieces.AddBytes(value.Bytes.Span);
                return true;
            case ContentKind.Time:
                pieces.AddNumber((value.Number - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond);
                // No event has a finer time (EVENT-10). If one comes all the same, two that differ would look the same.
                return value.Number % TimeSpan.TicksPerMillisecond == 0;
            default:
                // Without a form for the value, the event can't be compared.
                return false;
        }
    }

    /// <summary>A name, and where it stands in the event.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct OrderedName(string name, int index)
    {
        internal string Name => name;

        internal int Index => index;
    }
}
