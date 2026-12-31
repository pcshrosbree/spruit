using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Spruit.Envelopes.Checking;

/// <summary>An event in the list: its run, its number and its hash. It has 40 bytes, and no text that would show the hash.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct DeliveredEvent(RunName run, long number, UInt128 hash)
{
    // A UInt128 would have the struct begin at a multiple of 16 bytes, and so take 48.
    private readonly ulong _runHigh = (ulong)(run.Bits >> 64);
    private readonly ulong _runLow = (ulong)run.Bits;
    private readonly ulong _hashHigh = (ulong)(hash >> 64);
    private readonly ulong _hashLow = (ulong)hash;
    private readonly long _number = number;

    /// <summary>A part of the hash that serves to find the event.</summary>
    internal uint PartOfHash => (uint)_hashLow;

    /// <summary>Whether the other one has the same run and number.</summary>
    internal bool HasNumberOf(in DeliveredEvent other) =>
        _number == other._number && _runLow == other._runLow && _runHigh == other._runHigh;

    /// <summary>Whether it is the same event: the run, the number and the hash are equal.</summary>
    internal bool IsSameAs(in DeliveredEvent other) =>
        _hashLow == other._hashLow && _hashHigh == other._hashHigh && HasNumberOf(other);
}

/// <summary>The latest events that a check has delivered, each once (CHECK-12). When it is full, the one that went in first goes out.</summary>
/// <remarks>
/// <para>
/// Two tables find an event: one goes by its hash, and one by its run and number. The second has one group for all events with the same run and number,
/// and only counts them. So thousands of different events with one number make neither a longer way.
/// </para>
/// <para>
/// Where something stands in a table comes from a hash with the check's secret key. So the ways stay as short as chance makes them, whatever strangers send.
/// The room grows with the events, by doubling, and is then used again.
/// </para>
/// <para>
/// Every search ends. From each place of a table, a chain leads through its events or groups. One goes in only at the front, and only when it is in no
/// chain: it is new, or was taken out just before. So each stands in one chain once, no chain comes back to itself, and none is longer than the list. What
/// strangers send decides at most in which chain an event stands, and never where a chain leads. Nothing between the first change and the last can fail.
/// </para>
/// </remarks>
/// <param name="most">So many events there is room for, 1 or more.</param>
internal sealed class DeliveredEvents(int most)
{
    /// <summary>The room for events of every check outside of tests.</summary>
    internal const int Most = 16_384;

    private const int FirstRoom = 16;

    /// <summary>In place of an index: there is none.</summary>
    private const int None = -1;

    /// <summary>The events, in the order in which they went in. Once there are as many as may be, the oldest stands at <see cref="_oldest"/>.</summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private DeliveredEvent[] _events = [];

    /// <summary>For the event with the same index, the next one with its place in the table of hashes, and its group.</summary>
    private Link[] _links = [];

    /// <summary>There are never more groups than events. An unused one is in the list that begins with <see cref="_freeGroup"/>.</summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private Group[] _groups = [];

    // Where something stands in these two is a part of its hash, so a debugger's view hides them too.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private int[] _byHash = [];

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private int[] _byNumber = [];

    private int _oldest;
    private int _groupCount;
    private int _freeGroup = None;

    internal int Count { get; private set; }

    /// <summary>How many events and groups were looked at so far. A test shows with it that no event makes for a long way.</summary>
    internal long Steps { get; private set; }

    /// <summary>Whether this very event is in the list.</summary>
    internal bool Has(in DeliveredEvent one)
    {
        if (Count == 0)
        {
            return false;
        }
        for (int i = _byHash[PlaceOf(one.PartOfHash)]; i != None; i = _links[i]._next)
        {
            Steps++;
            if (_events[i].IsSameAs(one))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether an event with the same run and number is in the list.</summary>
    /// <param name="one">The event.</param>
    /// <param name="numberHash">The hash of its run and number alone, with the secret key.</param>
    internal bool HasNumber(in DeliveredEvent one, uint numberHash) => FindGroup(one, numberHash) != None;

    /// <summary>Puts an event in that isn't there.</summary>
    /// <param name="one">The event.</param>
    /// <param name="numberHash">The hash of its run and number alone, with the secret key.</param>
    internal void Add(in DeliveredEvent one, uint numberHash)
    {
        int index;
        if (Count == most)
        {
            index = _oldest;
            _oldest = (_oldest + 1) % most;
            TakeOut(index);
        }
        else
        {
            if (Count == _events.Length)
            {
                Grow();
            }
            index = Count;
            Count++;
        }
        int group = FindGroup(one, numberHash);
        if (group == None)
        {
            group = AddGroup(numberHash);
        }
        _events[index] = one;
        _groups[group]._count++;
        _groups[group]._latest = index;
        _links[index]._group = group;
        LinkByHash(index);
    }

    private int FindGroup(in DeliveredEvent one, uint numberHash)
    {
        if (_groupCount == 0)
        {
            return None;
        }
        for (int i = _byNumber[PlaceOf(numberHash)]; i != None; i = _groups[i]._next)
        {
            Steps++;
            if (_events[_groups[i]._latest].HasNumberOf(one))
            {
                return i;
            }
        }
        return None;
    }

    private int AddGroup(uint numberHash)
    {
        int group = _freeGroup;
        if (group == None)
        {
            group = _groupCount;
            _groupCount++;
        }
        else
        {
            _freeGroup = _groups[group]._next;
        }
        _groups[group] = new Group { _numberHash = numberHash };
        LinkByNumber(group);
        return group;
    }

    /// <summary>Takes the oldest event out of both tables.</summary>
    private void TakeOut(int index)
    {
        ref int link = ref _byHash[PlaceOf(_events[index].PartOfHash)];
        while (link != index)
        {
            Steps++;
            link = ref _links[link]._next;
        }
        link = _links[index]._next;

        int group = _links[index]._group;
        _groups[group]._count--;
        if (_groups[group]._count > 0)
        {
            // The latest event of the group is still there, since events go out in the order in which they went in.
            return;
        }
        link = ref _byNumber[PlaceOf(_groups[group]._numberHash)];
        while (link != group)
        {
            Steps++;
            link = ref _groups[link]._next;
        }
        link = _groups[group]._next;
        _groups[group]._next = _freeGroup;
        _freeGroup = group;
    }

    /// <summary>Doubles the room, up to the limit. All memory is there before anything changes, so that a lack of it leaves the list as it was.</summary>
    private void Grow()
    {
        int room = Math.Min(Math.Max(FirstRoom, 2 * _events.Length), most);
        int places = (int)BitOperations.RoundUpToPowerOf2((uint)room);
        var events = new DeliveredEvent[room];
        var links = new Link[room];
        var groups = new Group[room];
        int[] byHash = new int[places];
        int[] byNumber = new int[places];
        _events.CopyTo(events, 0);
        _links.CopyTo(links, 0);
        _groups.CopyTo(groups, 0);
        Array.Fill(byHash, None);
        Array.Fill(byNumber, None);
        (_events, _links, _groups, _byHash, _byNumber) = (events, links, groups, byHash, byNumber);
        for (int i = 0; i < Count; i++)
        {
            LinkByHash(i);
        }
        // Events go out only when the list no longer grows, so every group is in use.
        for (int i = 0; i < _groupCount; i++)
        {
            LinkByNumber(i);
        }
    }

    private void LinkByHash(int index)
    {
        ref int first = ref _byHash[PlaceOf(_events[index].PartOfHash)];
        _links[index]._next = first;
        first = index;
    }

    private void LinkByNumber(int group)
    {
        ref int first = ref _byNumber[PlaceOf(_groups[group]._numberHash)];
        _groups[group]._next = first;
        first = group;
    }

    /// <summary>Both tables have the same number of places, a power of two.</summary>
    private int PlaceOf(uint hash) => (int)(hash & (uint)(_byHash.Length - 1));

    [StructLayout(LayoutKind.Auto)]
    private struct Link
    {
        /// <summary>The next event with the same place in the table of hashes.</summary>
        internal int _next;

        internal int _group;
    }

    /// <summary>All events of the list with one run and number.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Group
    {
        internal uint _numberHash;

        internal int _count;

        /// <summary>The event that went in last. It shows the run and the number.</summary>
        internal int _latest;

        /// <summary>The next group with the same place in the table, or the next unused one.</summary>
        internal int _next;
    }
}
