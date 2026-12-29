using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// What the stream cases cannot show: that a resolver keeps nothing between events, its state after a fault, what it allocates
/// and what it keeps in memory, very many keys, and values that no Capture file can hold.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class EventResolverTests
{
    private const long Time = 1_797_546_074_123;
    private const int Rounds = 10;

    private static readonly string[] s_textFields =
    [
        "message-id",
        "to",
        "subject",
        "reply-to",
        "correlation-id",
        "content-type",
        "content-encoding",
        "group-id",
        "reply-to-group-id",
    ];

    private static StoredProperty Long(string key, long value) => new(key, BorrowedValue.OfLong(value));

    private static StoredProperty Text(string key, string value) =>
        new(key, BorrowedValue.OfText(Encoding.UTF8.GetBytes(value)));

    private static StoredProperty Bytes(string key, params byte[] value) => new(key, BorrowedValue.OfBytes(value));

    private static StoredEvent Stored(long sequenceNumber, StoredProperty[] system, StoredProperty[] own) =>
        new()
        {
            SequenceNumber = sequenceNumber,
            Offset = "100",
            SystemProperties = system,
            Properties = own,
            Body = null,
        };

    private static EventHubsEvent Resolve(EventResolver resolver, StoredEvent stored)
    {
        List<EventHubsEvent> events = [];
        resolver.ResolveBlock([stored], events).ShouldBeNull();
        return events.ShouldHaveSingleItem();
    }

    [Fact]
    public void Resolve_AfterAnEventWithDroppedKeys_HasNoneOfThem()
    {
        EventResolver resolver = new();
        StoredProperty[] twice = [Long("lost", 1), Long("lost", 2)];
        Resolve(resolver, Stored(1, [Long("x-opt-enqueued-time", Time), .. twice], twice)).Dropped.Count.ShouldBe(2);

        EventHubsEvent next = Resolve(resolver, Stored(2, [Long("x-opt-enqueued-time", Time)], []));

        next.Dropped.ShouldBeEmpty();
        next.Annotations.Entries.ShouldBeEmpty();
        next.Properties.Entries.ShouldBeEmpty();
    }

    /// <summary>To say that a number does not rise, nothing of the event has to be read, so it needs no memory.</summary>
    [Fact]
    public void ResolveBlock_ANumberThatDoesNotRise_IsFoundBeforeTheRestIsRead()
    {
        EventResolver resolver = new();
        int asked = 0;
        using CaptureFileTests.WatchedMemory<StoredProperty> memory = new([Long("x-opt-enqueued-time", Time)], () =>
            asked++
        );
        StoredEvent again = Stored(1, [], []);
        again.SystemProperties = memory.Memory;
        List<EventHubsEvent> events = [];

        EventError? error = resolver.ResolveBlock([Stored(1, [Long("x-opt-enqueued-time", Time)], []), again], events);

        error.ShouldNotBeNull().Fault.ShouldBe(EventFault.SequenceNumberNotRising);
        events.ShouldHaveSingleItem();
        asked.ShouldBe(0);
    }

    /// <summary>
    /// The events are the same as if this resolver had judged them, up to the count that was asked for. What one of them lost is not in the next.
    /// </summary>
    [Fact]
    public void MakeEvents_EventsThatWereJudged_AreThoseOfTheWholeWay()
    {
        StoredProperty[] twice = [Long("lost", 1), Long("lost", 2)];
        List<StoredEvent> block =
        [
            Stored(1, [Long("x-opt-enqueued-time", Time + 5), .. twice], twice),
            Stored(2, [Long("x-opt-enqueued-time", Time), Text("subject", "words")], [Long("own", 3)]),
            Stored(3, [Long("x-opt-enqueued-time", Time + 9)], []),
        ];
        block[0].Body = "bytes"u8.ToArray();
        block[1].Body = Array.Empty<byte>();
        List<EventHubsEvent> whole = [];
        new EventResolver().ResolveBlock(block, whole).ShouldBeNull();
        List<EventHubsEvent> made = [whole[2]];

        new EventResolver().MakeEvents(block, made, count: 2, greatest: null);

        made.Select(one => one.SequenceNumber).ShouldBe([1, 2]);
        foreach ((EventHubsEvent one, EventHubsEvent other) in made.Zip(whole))
        {
            one.MergeTime.ShouldBe(other.MergeTime);
            JsonNode
                .DeepEquals(
                    CanonicalForm.Written(one, includeOffset: true),
                    CanonicalForm.Written(other, includeOffset: true)
                )
                .ShouldBeTrue();
        }
        made[0].Dropped.Count.ShouldBe(2);
        made[1].Dropped.ShouldBeEmpty();
    }

    /// <summary>A read can begin in the middle of a block.</summary>
    [Fact]
    public void MakeEvents_FromAPlaceOn_MakesThoseAlone()
    {
        List<StoredEvent> block =
        [
            .. Enumerable.Range(1, 4).Select(number => Stored(number, [Long("x-opt-enqueued-time", Time)], [])),
        ];
        List<EventHubsEvent> made = [];

        new EventResolver().MakeEvents(block, made, count: 2, greatest: null, first: 1);

        made.Select(one => one.SequenceNumber).ShouldBe([2, 3]);
    }

    /// <summary>No event may come out with a time that nobody gave it.</summary>
    [Fact]
    public void MakeEvents_AnEventWithoutATime_IsNotMade()
    {
        List<EventHubsEvent> made = [];

        Should.Throw<InvalidOperationException>(() =>
            new EventResolver().MakeEvents([Stored(1, [], [])], made, count: 1, greatest: null)
        );

        made.ShouldBeEmpty();
    }

    /// <summary>What the resolver knows of the events that it has judged itself is as before.</summary>
    [Fact]
    public void MakeEvents_LaterEvents_ChangeNothingForTheNextOneThatIsJudged()
    {
        EventResolver resolver = new();
        Resolve(resolver, Stored(10, [Long("x-opt-enqueued-time", Time + 5)], []));

        resolver.MakeEvents([Stored(20, [Long("x-opt-enqueued-time", Time + 9)], [])], [], count: 1, greatest: null);

        (resolver.Last?.SequenceNumber, resolver.LastGiven).ShouldBe((10, 10));
        Resolve(resolver, Stored(11, [Long("x-opt-enqueued-time", Time + 4)], []))
            .MergeTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(Time + 5));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, 1)]
    public void MakeEvents_TheGreatestTimeBefore_IsTheMergeTimeIfItIsLater(int before, int merge)
    {
        List<EventHubsEvent> made = [];

        new EventResolver().MakeEvents(
            [Stored(1, [Long("x-opt-enqueued-time", Time)], [])],
            made,
            count: 1,
            DateTimeOffset.FromUnixTimeMilliseconds(Time + before)
        );

        made.ShouldHaveSingleItem().MergeTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(Time + merge));
    }

    [Fact]
    public void ResolveBlock_EventAtFault_GivesTheEventsBeforeItAndSaysWhere()
    {
        StoredProperty[] time = [Long("x-opt-enqueued-time", Time)];
        List<EventHubsEvent> events = [Resolve(new EventResolver(), Stored(9, time, []))];

        EventError? error = new EventResolver().ResolveBlock(
            [Stored(5, time, []), Stored(6, [], []), Stored(7, time, [])],
            events
        );

        error.ShouldBe(new EventError(EventFault.EnqueuedTimeUnusable, 1, 6));
        events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(5);
    }

    /// <summary>The hub leaves holes, so a number only has to be greater than the one before.</summary>
    [Theory]
    [InlineData(new long[] { 5, 9, 10 }, new long[] { })]
    [InlineData(new long[] { 5, 6 }, new long[] { 9, 10 })]
    public void ResolveBlock_HoleInTheNumbers_GivesEveryEvent(long[] firstBlock, long[] secondBlock)
    {
        StoredProperty[] time = [Long("x-opt-enqueued-time", Time)];
        EventResolver resolver = new();
        List<EventHubsEvent> events = [];
        List<long> numbers = [];

        foreach (long[] block in (long[][])[firstBlock, secondBlock])
        {
            resolver.ResolveBlock([.. block.Select(number => Stored(number, time, []))], events).ShouldBeNull();
            numbers.AddRange(events.Select(found => found.SequenceNumber));
        }

        numbers.ShouldBe([.. firstBlock, .. secondBlock]);
    }

    [Fact]
    public void Resolve_AfterAnEvent_LeavesTheEventAsItWas()
    {
        EventResolver resolver = new();
        StoredProperty[] system = [Long("x-opt-enqueued-time", Time), Long("first", 1)];
        EventHubsEvent first = Resolve(resolver, Stored(1, system, [Long("a", 1), Long("b", 1), Long("b", 2)]));

        Resolve(
            resolver,
            Stored(2, [Long("x-opt-enqueued-time", Time), Long("second", 2)], [Long("c", 3), Long("c", 4)])
        );

        first.Annotations.Entries.ShouldBe([Long("first", 1)]);
        first.Properties.Entries.ShouldBe([Long("a", 1)]);
        first.Dropped.ShouldBe([new DroppedKey(DroppedPlace.Property, "b")]);
    }

    [Fact]
    public void Resolve_DroppedKeys_CannotBeChangedByAProgram()
    {
        StoredProperty[] own = [Long("twice", 1), Long("twice", 2)];

        EventHubsEvent found = Resolve(new EventResolver(), Stored(1, [Long("x-opt-enqueued-time", Time)], own));

        IList<DroppedKey> dropped = found.Dropped.ShouldBeAssignableTo<IList<DroppedKey>>().ShouldNotBeNull();
        Should.Throw<NotSupportedException>(() => dropped[0] = default);
        found.Dropped.ShouldNotBeAssignableTo<DroppedKey[]>();
    }

    /// <summary>No Capture file can hold one, since the union has no null there. The stored event can.</summary>
    [Theory]
    [InlineData("annotation")]
    [InlineData("message-id")]
    [InlineData("x-opt-partition-key")]
    public void Resolve_SystemPropertyThatIsNull_LeavesItOutAndDoesNotReportIt(string key)
    {
        StoredProperty[] system = [Long("x-opt-enqueued-time", Time), new(key, BorrowedValue.Null)];

        EventHubsEvent found = Resolve(new EventResolver(), Stored(1, system, []));

        found.Annotations.Entries.ShouldBeEmpty();
        found.Fields.ShouldBeSameAs(MessageFields.None);
        found.PartitionKey.ShouldBeNull();
        found.Dropped.ShouldBeEmpty();
    }

    /// <summary>Repeats are looked for before a null is left out (EVENT-15).</summary>
    [Fact]
    public void Resolve_SystemPropertyThatIsNullTwice_ReportsIt()
    {
        StoredProperty subject = new("subject", BorrowedValue.Null);

        EventHubsEvent found = Resolve(
            new EventResolver(),
            Stored(1, [Long("x-opt-enqueued-time", Time), subject, subject], [])
        );

        found.Fields.ShouldBeSameAs(MessageFields.None);
        found.Dropped.ShouldBe([new DroppedKey(DroppedPlace.Field, "subject")]);
    }

    [Fact]
    public void ResolveBlock_TimeRepeatedWithAnotherKeyBetween_IsAFault()
    {
        StoredProperty time = Long("x-opt-enqueued-time", Time);

        EventError? error = new EventResolver().ResolveBlock([Stored(1, [time, Long("between", 2), time], [])], []);

        error.ShouldBe(new EventError(EventFault.EnqueuedTimeUnusable, 0, 1));
    }

    [Fact]
    public void ResolveBlock_FirstNumberOfAFile_CanBeAny()
    {
        StoredProperty[] time = [Long("x-opt-enqueued-time", Time)];
        List<EventHubsEvent> events = [];

        new EventResolver().ResolveBlock([Stored(long.MinValue, time, []), Stored(0, time, [])], events).ShouldBeNull();

        events.Select(found => found.SequenceNumber).ShouldBe([long.MinValue, 0]);
    }

    /// <summary>All events without a field share one object, so a field set on it would show in every one of them.</summary>
    [Fact]
    public void Resolve_EveryFieldSet_LeavesTheSharedEmptyFieldsEmpty()
    {
        EventResolver resolver = new();
        StoredProperty time = Long("x-opt-enqueued-time", Time);
        PropertyInfo[] members = typeof(MessageFields).GetProperties();
        members.Length.ShouldBe(13);
        MessageFields before = Resolve(resolver, Stored(1, [time], [])).Fields;

        MessageFields set = Resolve(
            resolver,
            Stored(
                2,
                [
                    time,
                    .. s_textFields.Select(key => Text(key, "text")),
                    Text("absolute-expiry-time", "2026-12-20T10:00:00.1230000Z"),
                    Text("creation-time", "2026-12-20T10:00:00.1230000Z"),
                    Bytes("user-id", 1),
                    Long("group-sequence", 1),
                ],
                []
            )
        ).Fields;
        MessageFields after = Resolve(resolver, Stored(3, [time], [])).Fields;

        members.Where(member => member.GetValue(set) is null).ShouldBeEmpty();
        members.Where(member => member.GetValue(before) is not null).ShouldBeEmpty();
        after.ShouldBeSameAs(before);
    }

    [Fact]
    public void Resolve_BothTimeFields_KeepsBoth()
    {
        StoredProperty[] system =
        [
            Long("x-opt-enqueued-time", Time),
            Text("absolute-expiry-time", "1970-01-01T00:00:00.0020000Z"),
            Text("creation-time", "1970-01-01T00:00:00.0010000Z"),
        ];

        MessageFields fields = Resolve(new EventResolver(), Stored(1, system, [])).Fields;

        fields.AbsoluteExpiryTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(2));
        fields.CreationTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1));
    }

    /// <summary>
    /// No reader goes on after a fault. Here it shows that the state is still that of the last event that came out.
    /// </summary>
    [Fact]
    public void ResolveBlock_EventAtFault_LeavesTheStateAsItWas()
    {
        EventResolver resolver = new();
        List<EventHubsEvent> events = [];
        StoredEvent noOffset = new()
        {
            SequenceNumber = 6,
            Offset = "",
            SystemProperties = new[] { Long("x-opt-enqueued-time", 200) },
            Properties = [],
            Body = null,
        };
        resolver
            .ResolveBlock([Stored(5, [Long("x-opt-enqueued-time", 100)], []), noOffset], events)
            .ShouldBe(new EventError(EventFault.OffsetUnusable, 1, 6, DateTimeOffset.FromUnixTimeMilliseconds(200)));

        resolver.ResolveBlock([Stored(6, [Long("x-opt-enqueued-time", 50)], [])], events).ShouldBeNull();

        events.ShouldHaveSingleItem().MergeTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(100));
    }

    /// <summary>A fault does not make the resolver forget the last event that came out.</summary>
    [Fact]
    public void ResolveBlock_NumberFromBeforeAFault_IsStillRefusedAfterIt()
    {
        StoredProperty[] time = [Long("x-opt-enqueued-time", Time)];
        EventResolver resolver = new();
        resolver
            .ResolveBlock([Stored(5, time, []), Stored(6, [], [])], [])
            .ShouldBe(new EventError(EventFault.EnqueuedTimeUnusable, 1, 6));

        EventError? error = resolver.ResolveBlock([Stored(5, time, [])], []);

        error.ShouldBe(new EventError(EventFault.SequenceNumberNotRising, 0, 5));
    }

    [Fact]
    public void Resolve_TimeFieldOfAnotherForm_MakesNoFields()
    {
        StoredProperty[] system = [Long("x-opt-enqueued-time", Time), Text("creation-time", "2026-12-20")];

        Resolve(new EventResolver(), Stored(1, system, [])).Fields.ShouldBeSameAs(MessageFields.None);
        AllocatedFor(system, [])
            .ShouldBe(AllocatedByAnEvent(properties: 0, annotations: 0, dropped: 1, fields: false, key: null));
    }

    /// <summary>The shared cases have a number in their place, which no check of the type would have to refuse.</summary>
    [Theory]
    [InlineData("creation-time")]
    [InlineData("absolute-expiry-time")]
    public void Resolve_TimeFieldWithBytes_DropsIt(string key)
    {
        StoredProperty[] system = [Long("x-opt-enqueued-time", Time), Bytes(key, 0)];

        EventHubsEvent found = Resolve(new EventResolver(), Stored(1, system, []));

        found.Fields.ShouldBeSameAs(MessageFields.None);
        found.Dropped.ShouldBe([new DroppedKey(DroppedPlace.Field, key)]);
    }

    [Fact]
    public void Resolve_ALargeMapWithOneRepeatedKey_DropsThatKeyAlone()
    {
        const int Many = 16_384;
        StoredProperty[] own = [.. Enumerable.Range(0, Many).Select(i => Long($"key-{i}", i)), Long("key-0", 0)];

        EventHubsEvent found = Resolve(new EventResolver(), Stored(1, [Long("x-opt-enqueued-time", Time)], own));

        found.Dropped.ShouldBe([new DroppedKey(DroppedPlace.Property, "key-0")]);
        found.Properties.Entries.OrderBy(entry => entry.Long).ShouldBe(own[1..^1]);
    }

    [Fact]
    public void Resolve_AllPropertiesKept_GivesTheStoredArray()
    {
        StoredProperty[] own = [Long("b", 1), Long("a", 2)];

        EventHubsEvent found = Resolve(new EventResolver(), Stored(1, [Long("x-opt-enqueued-time", Time)], own));

        found.Properties.Entries.ShouldBeSameAs(own);
    }

    /// <summary>What it allocates for this event once it is warm, in <see cref="Rounds"/> calls.</summary>
    private static long AllocatedFor(StoredProperty[] system, StoredProperty[] own)
    {
        // Made before the measurement: a block for each call, since the numbers have to rise.
        List<StoredEvent>[] blocks =
        [
            .. Enumerable
                .Range(1, Rounds * Allocations.Groups)
                .Select(number => (List<StoredEvent>)[Stored(number, system, own)]),
        ];
        EventResolver resolver = new();
        List<EventHubsEvent> events = [];
        int next = 0;
        long allocated = Allocations.InRounds(Rounds, () => resolver.ResolveBlock(blocks[next++], events));
        events.ShouldHaveSingleItem();
        return allocated;
    }

    /// <summary>What an event with this many values of its own allocates, in <see cref="Rounds"/> calls.</summary>
    private static long AllocatedByAnEvent(int properties, int annotations, int dropped, bool fields, byte[]? key)
    {
        EventHubsEvent? kept = null;
        long allocated = Allocations.InRounds(Rounds, () =>
            kept = new EventHubsEvent
            {
                SequenceNumber = 1,
                Offset = "100",
                StoredBody = null,
                EnqueuedTime = default,
                MergeTime = default,
                PartitionKey = key is null ? null : Encoding.UTF8.GetString(key),
                Properties = new EventProperties(properties == 0 ? [] : new StoredProperty[properties]),
                Annotations = new EventProperties(annotations == 0 ? [] : new StoredProperty[annotations]),
                Fields = fields ? new MessageFields() : MessageFields.None,
                Dropped = dropped == 0 ? [] : Array.AsReadOnly(new DroppedKey[dropped]),
            }
        );
        GC.KeepAlive(kept);
        allocated.ShouldBeGreaterThan(0);
        return allocated;
    }

    [Fact]
    public void Resolve_EverythingKept_AllocatesTheEventAlone()
    {
        long allocated = AllocatedFor(
            [Long("x-opt-enqueued-time", Time), Text("x-opt-partition-key", "key")],
            [Long("a", 1), Text("b", "text"), Long("c", 3)]
        );

        allocated.ShouldBe(AllocatedByAnEvent(properties: 0, annotations: 0, dropped: 0, fields: false, key: null));
    }

    [Fact]
    public void Resolve_ValuesOfEachKind_AllocatesTheEventAndWhatItHolds()
    {
        byte[] key = "key"u8.ToArray();

        long allocated = AllocatedFor(
            [
                Long("x-opt-enqueued-time", Time),
                Bytes("x-opt-kafka-key", key),
                Long("annotation", 1),
                Text("subject", "text"),
                Bytes("user-id", 1),
                Long("group-sequence", 1),
                Text("creation-time", "2026-12-20T10:00:00.1230000Z"),
                Long("to", 1),
            ],
            [Long("a", 1), Long("twice", 1), Long("twice", 2)]
        );

        allocated.ShouldBe(AllocatedByAnEvent(properties: 1, annotations: 2, dropped: 2, fields: true, key));
    }

    [Fact]
    public void Resolve_KafkaKeyThatIsNoText_AllocatesNothingForIt()
    {
        long allocated = AllocatedFor([Long("x-opt-enqueued-time", Time), Bytes("x-opt-kafka-key", 0xff)], []);

        allocated.ShouldBe(AllocatedByAnEvent(properties: 0, annotations: 1, dropped: 0, fields: false, key: null));
    }

    /// <summary>The text for the earliest time is replaced by another. That one must not be made anew each time.</summary>
    [Theory]
    [InlineData("creation-time", "2026-12-20T10:00:00.1230000Z")]
    [InlineData("subject", "another text")]
    [InlineData("user-id", "another text")]
    [InlineData("annotation", "another text")]
    public void Resolve_TextThatIsReplaced_AllocatesNoMoreThanAnother(string key, string another)
    {
        long replaced = AllocatedFor([Long("x-opt-enqueued-time", Time), Text(key, "0001-01-01T00:00:00.0000000")], []);

        replaced.ShouldBe(AllocatedFor([Long("x-opt-enqueued-time", Time), Text(key, another)], []));
    }

    private static WeakReference ToTheArrayOf(StoredProperty entry)
    {
        MemoryMarshal.TryGetArray(entry.Bytes, out ArraySegment<byte> segment).ShouldBeTrue();
        return new WeakReference(segment.Array);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (EventHubsEvent Kept, WeakReference Dropped) ResolveWithADroppedValue()
    {
        StoredProperty lost = Bytes("lost", 1);
        StoredEvent stored = Stored(1, [Long("x-opt-enqueued-time", Time)], [lost, Bytes("lost", 2)]);
        return (Resolve(new EventResolver(), stored), ToTheArrayOf(lost));
    }

    [Fact]
    public void Resolve_ValueThatIsDropped_IsNotKeptByTheEvent()
    {
        (EventHubsEvent kept, WeakReference dropped) = ResolveWithADroppedValue();

        Collect();

        dropped.IsAlive.ShouldBeFalse();
        GC.KeepAlive(kept);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference System, WeakReference Own, WeakReference Key) ResolveAndForget(
        EventResolver resolver,
        StoredProperty[] time,
        bool isJudged
    )
    {
        // Made here, since a literal is never collected.
        string twice = new('t', 3);
        StoredProperty annotation = Bytes("annotation", 1);
        StoredProperty property = Bytes("property", 2);
        StoredEvent stored = Stored(1, [.. time, annotation, Long(twice, 1), Long(twice, 2)], [property]);
        if (isJudged)
        {
            resolver.MakeEvents([stored], [], count: 1, greatest: null);
        }
        else
        {
            resolver.ResolveBlock([stored], []);
        }
        return (ToTheArrayOf(annotation), ToTheArrayOf(property), new WeakReference(twice));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void ResolveBlock_AfterABlock_KeepsNoneOfItsValues(bool hasATime, bool isJudged)
    {
        EventResolver resolver = new();

        (WeakReference system, WeakReference own, WeakReference key) = ResolveAndForget(
            resolver,
            hasATime ? [Long("x-opt-enqueued-time", Time)] : [],
            isJudged
        );
        Collect();

        system.IsAlive.ShouldBeFalse();
        own.IsAlive.ShouldBeFalse();
        key.IsAlive.ShouldBeFalse();
        GC.KeepAlive(resolver);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ResolveUpTo(StoredEvent lack, EventResolver resolver)
    {
        StoredProperty property = Bytes("property", 2);
        List<StoredEvent> block = [Stored(1, [Long("x-opt-enqueued-time", Time)], [property]), lack];
        Should.Throw<OutOfMemoryException>(() => resolver.ResolveBlock(block, []));
        return ToTheArrayOf(property);
    }

    [Fact]
    public void ResolveBlock_AfterALackOfMemory_KeepsNoneOfItsValues()
    {
        EventResolver resolver = new();
        using CaptureFileTests.WatchedMemory<StoredProperty> memory = new([Long("x-opt-enqueued-time", Time)], () =>
            GC.KeepAlive(new byte[int.MaxValue])
        );
        StoredEvent lack = Stored(2, [], []);
        lack.SystemProperties = memory.Memory;

        WeakReference own = ResolveUpTo(lack, resolver);
        Collect();

        own.IsAlive.ShouldBeFalse();
        GC.KeepAlive(resolver);
    }

    /// <summary>MERGE-2: the merge time goes on over the whole read.</summary>
    [Fact]
    public void Release_BetweenTwoEvents_KeepsTheMergeTime()
    {
        EventResolver resolver = new();
        DateTimeOffset later = Resolve(resolver, Stored(1, [Long("x-opt-enqueued-time", Time)], [])).EnqueuedTime;

        resolver.Release();

        EventHubsEvent next = Resolve(resolver, Stored(2, [Long("x-opt-enqueued-time", Time - 1)], []));
        next.EnqueuedTime.ShouldBeLessThan(later);
        next.MergeTime.ShouldBe(later);
    }

    internal const int ManyProperties = 1000;

    /// <summary>
    /// What two events of <see cref="ManyProperties"/> cost, numbered from <paramref name="first"/>. The first one keeps all of
    /// them and the second one none, so that each list of the resolver is needed.
    /// </summary>
    internal static long CostOfLargeEvents(EventResolver resolver, long first)
    {
        StoredProperty[] time = [Long("x-opt-enqueued-time", Time)];
        StoredProperty[] all = [.. Enumerable.Range(0, ManyProperties).Select(number => Long($"{number}", number))];
        StoredProperty[] none =
        [
            .. Enumerable.Range(0, ManyProperties).Select(number => Long($"{number / 2}", number)),
        ];
        List<StoredEvent> block = [Stored(first, time, all), Stored(first + 1, time, none)];
        List<EventHubsEvent> events = new(block.Count);
        long before = GC.GetAllocatedBytesForCurrentThread();
        EventError? error = resolver.ResolveBlock(block, events);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        error.ShouldBeNull();
        return allocated;
    }

    /// <summary>Whatever it still had would make the next events cheaper than they are for a new one.</summary>
    [Fact]
    public void Release_AfterLargeEvents_LeavesNoMoreRoomThanANewOneHas()
    {
        (long ofNew, long ofReleased) = Allocations.WithoutCollections(() =>
        {
            long[] first = new long[Allocations.Groups];
            long[] then = new long[Allocations.Groups];
            for (int group = 0; group < Allocations.Groups; group++)
            {
                EventResolver resolver = new();
                first[group] = CostOfLargeEvents(resolver, 1);
                resolver.Release();
                then[group] = CostOfLargeEvents(resolver, 3);
            }
            return (Allocations.Middle(first), Allocations.Middle(then));
        });

        ofReleased.ShouldBe(ofNew);
    }

    /// <summary>The rule is that by which the event would come out.</summary>
    [Fact]
    public void EnqueuedTimeOf_AnEventThatIsOnlyLookedAt_FollowsTheSameRule()
    {
        const string Key = "x-opt-enqueued-time";
        DateTimeOffset? TimeOf(params StoredProperty[] system) => EventResolver.EnqueuedTimeOf(Stored(1, system, []));

        TimeOf(Long("other", 1), Long(Key, 100)).ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(100));
        TimeOf().ShouldBeNull();
        TimeOf(Long(Key, 100), Long(Key, 100)).ShouldBeNull();
        TimeOf(Long(Key, long.MaxValue)).ShouldBeNull();
        TimeOf(new StoredProperty(Key, BorrowedValue.Null)).ShouldBeNull();
    }
}
