using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs;

/// <summary>The properties or the annotations of an event: each key once, in no promised order. Keys are compared exactly.</summary>
/// <remarks>
/// They are the event's contents. A logger or a formatter that goes through a collection, such as F#'s <c>%A</c>, prints them.
/// </remarks>
[SuppressMessage(
    "Naming",
    "CA1710:Identifiers should have correct suffix",
    Justification = "Event Hubs calls them properties."
)]
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "It is a view of a list whose order means nothing. Comparing two would have to sort them."
)]
public readonly struct EventProperties : IReadOnlyCollection<KeyValuePair<string, PropertyValue>>
{
    private readonly StoredProperty[]? _entries;

    internal EventProperties(StoredProperty[] entries) => _entries = entries;

    internal StoredProperty[] Entries => _entries ?? [];

    /// <summary>How many there are.</summary>
    public int Count => Entries.Length;

    /// <summary>Looks for a key. It looks at one entry after the other, since most events have few.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">Its value, or a null value if the key is not there.</param>
    /// <returns>Whether the key is there.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    public bool TryGetValue(string key, out PropertyValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        foreach (ref readonly StoredProperty entry in Entries.AsSpan())
        {
            if (string.Equals(entry.Key, key, StringComparison.Ordinal))
            {
                value = entry.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Goes through the entries. A <c>foreach</c> over this type allocates nothing. One over <see cref="IEnumerable{T}"/>, as in
    /// LINQ, does.
    /// </summary>
    /// <returns>The enumerator.</returns>
    public Enumerator GetEnumerator() => new(Entries);

    IEnumerator<KeyValuePair<string, PropertyValue>> IEnumerable<KeyValuePair<string, PropertyValue>>.GetEnumerator()
    {
        foreach (KeyValuePair<string, PropertyValue> entry in this)
        {
            yield return entry;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<KeyValuePair<string, PropertyValue>>)this).GetEnumerator();

    /// <summary>Where a <c>foreach</c> over the entries is.</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "As with the enumerator of List<T>: a foreach finds it, and no program names it."
    )]
    [SuppressMessage(
        "Performance",
        "CA1815:Override equals and operator equals on value types",
        Justification = "Nobody compares two of them."
    )]
    public struct Enumerator
    {
        private readonly StoredProperty[]? _entries;

        /// <summary>The place of the next entry, so that a default enumerator is one at the start of no entries.</summary>
        private int _next;

        internal Enumerator(StoredProperty[] entries) => _entries = entries;

        /// <summary>The entry that it is at.</summary>
        public readonly KeyValuePair<string, PropertyValue> Current =>
            _entries is null || _next == 0 ? default : new(_entries[_next - 1].Key, _entries[_next - 1].Value);

        /// <summary>Goes to the next entry.</summary>
        /// <returns>Whether there is one.</returns>
        public bool MoveNext()
        {
            if (_entries is null || _next == _entries.Length)
            {
                return false;
            }
            _next++;
            return true;
        }
    }
}
