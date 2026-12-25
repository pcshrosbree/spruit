using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Spruit.EventHubs.Tests.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>The memory that a read uses again, over blocks and files.</summary>
[Collection(MeasuringTests.Name)]
public sealed class ReadStateTests
{
    /// <summary>More events, each with a system property, than those for which the memory is always kept.</summary>
    private const int Many = 20_000;

    private static readonly byte[] s_deflated = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "testdata/partition/file-with-another-header/blobs/2.avro")
    );

    /// <summary>A file with these blocks, whose numbers go on behind the last event of the read.</summary>
    private static CaptureFileReader NextFile(ReadState state, params int[] counts)
    {
        long first = (state.Resolver.Last?.SequenceNumber ?? 0) + 1;
        return new CaptureFileReader(CaptureFileTests.FileFrom(first, counts), CaptureLimits.Default, state);
    }

    private static void ReadOn(ReadState state, params int[] counts)
    {
        CaptureFileReader reader = NextFile(state, counts);
        while (reader.ReadBlock())
        {
            reader.ThrowIfAtFault();
        }
    }

    /// <summary>
    /// Decompresses and decodes all blocks of a file. Its events may be refused, since the same file can come again: for the
    /// decompressor alone.
    /// </summary>
    private static void ReadAll(ReadState state, byte[] file)
    {
        CaptureFileReader reader = new(file, CaptureLimits.Default, state);
        while (reader.ReadBlock()) { }
    }

    /// <summary>Whether the state still has the memory for a block of <see cref="Many"/> events.</summary>
    private static bool HasRoomForMany(ReadState state) => state.Events.EnsureCapacity(0) >= Many;

    /// <summary>
    /// The object of the block's first event, which the next block uses first, and how long the array is that the next block
    /// uses for system properties. That is the one of the last event: a block that grows leaves the earlier ones in smaller arrays.
    /// </summary>
    private static (StoredEvent First, int Room) UsedAgain(ReadState state)
    {
        List<StoredEvent> events = state.Stored.Events;
        MemoryMarshal.TryGetArray(events[^1].SystemProperties, out ArraySegment<StoredProperty> entries).ShouldBeTrue();
        return (events[0], entries.Array.ShouldNotBeNull().Length);
    }

    private static ReadState AfterALargeBlock()
    {
        ReadState state = new();
        ReadOn(state, Many);
        HasRoomForMany(state).ShouldBeTrue();
        return state;
    }

    /// <summary>The memory goes when the next block starts, since the last one is still in use. An empty block counts too.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public void ReadBlock_SixteenSmallBlocksBehindALargeOne_GiveTheMemoryBack(int small)
    {
        ReadState state = AfterALargeBlock();
        CaptureFileReader reader = NextFile(state, [.. Enumerable.Repeat(small, SpareRoom.Blocks), 1]);
        for (int block = 0; block < SpareRoom.Blocks; block++)
        {
            reader.ReadBlock().ShouldBeTrue();
            reader.ThrowIfAtFault();
            HasRoomForMany(state).ShouldBeTrue($"block {block}");
        }

        reader.ReadBlock().ShouldBeTrue();

        HasRoomForMany(state).ShouldBeFalse();
    }

    /// <summary>Each block counts once, and the end of a file is no block.</summary>
    [Fact]
    public void ReadBlock_FifteenSmallFilesBehindALargeOne_KeepTheMemory()
    {
        ReadState state = AfterALargeBlock();
        for (int file = 1; file < SpareRoom.Blocks; file++)
        {
            ReadOn(state, 1);
        }
        HasRoomForMany(state).ShouldBeTrue();

        // The sixteenth, and then the end of its file.
        ReadOn(state, 1);

        HasRoomForMany(state).ShouldBeFalse();
    }

    /// <summary>A large block now and then does not cost new memory each time.</summary>
    [Fact]
    public void ReadBlock_ALargeBlockAfterEachFifteenSmallOnes_KeepsTheMemory()
    {
        ReadState state = AfterALargeBlock();
        int[] blocks = [.. Enumerable.Repeat(1, SpareRoom.Blocks - 1), Many];
        CaptureFileReader reader = NextFile(state, [.. blocks, .. blocks, .. blocks]);
        while (reader.ReadBlock())
        {
            reader.ThrowIfAtFault();
            HasRoomForMany(state).ShouldBeTrue();
        }
    }

    /// <summary>The state counts for all that it has: the list of events, their objects and what the batch keeps for them.</summary>
    [Fact]
    public void ReadBlock_BehindSixteenSmallBlocks_HasNewObjectsAndASmallArray()
    {
        ReadState state = new();
        CaptureFileReader reader = NextFile(state, [Many, .. Enumerable.Repeat(1, SpareRoom.Blocks + 1)]);
        reader.ReadBlock().ShouldBeTrue();
        (StoredEvent first, int room) = UsedAgain(state);
        room.ShouldBeGreaterThanOrEqualTo(Many / 2);
        for (int block = 0; block < SpareRoom.Blocks; block++)
        {
            reader.ReadBlock().ShouldBeTrue();
            UsedAgain(state).ShouldBe((first, room), $"block {block}");
        }

        reader.ReadBlock().ShouldBeTrue();

        (StoredEvent next, room) = UsedAgain(state);
        next.ShouldNotBeSameAs(first);
        room.ShouldBeLessThan(100);
    }

    /// <summary>
    /// A block of so many events, each with so many system properties and so long a time text. Gives the first event's object and
    /// the two arrays that the batch uses for the rest.
    /// </summary>
    private static (StoredEvent First, StoredProperty[] Properties, byte[] Times) Block(
        ReadState state,
        int events,
        int each
    )
    {
        state.StartBlock();
        CaptureBatch batch = state.Stored;
        batch.Clear(long.MaxValue);
        byte[] time = new byte[each];
        for (int number = 1; number <= events; number++)
        {
            batch.StartEvent(0, number, "100"u8, time);
            for (int property = 0; property < each; property++)
            {
                batch.AddSystemProperty("key"u8, BorrowedValue.OfLong(property));
            }
            batch.EndEvent();
        }
        state.CountBlock();
        MemoryMarshal
            .TryGetArray(batch.Events[^1].SystemProperties, out ArraySegment<StoredProperty> entries)
            .ShouldBeTrue();
        MemoryMarshal.TryGetArray(batch.Events[^1].EnqueuedTimeUtc, out ArraySegment<byte> times).ShouldBeTrue();
        return (batch.Events[0], entries.Array.ShouldNotBeNull(), times.Array.ShouldNotBeNull());
    }

    /// <summary>
    /// Few events can have half as much between them as many had, and many can have nothing. So the memory for the events goes or stays
    /// without that for what they have.
    /// </summary>
    [Theory]
    [InlineData(2, Many / 4)]
    [InlineData(Many, 0)]
    public void StartBlock_BehindBlocksThatNeedLittleOfOneKind_GivesBackThatKindAlone(int events, int each)
    {
        bool fewEvents = events < Many;
        ReadState state = new();
        (StoredEvent first, StoredProperty[] properties, byte[] times) = Block(state, Many, 1);
        for (int block = 0; block < SpareRoom.Blocks; block++)
        {
            (StoredEvent sameFirst, StoredProperty[] sameProperties, byte[] sameTimes) = Block(state, events, each);
            sameFirst.ShouldBeSameAs(first, $"block {block}");
            ReferenceEquals(sameProperties, properties).ShouldBeTrue($"block {block}");
            ReferenceEquals(sameTimes, times).ShouldBeTrue($"block {block}");
        }

        (StoredEvent nextFirst, StoredProperty[] nextProperties, byte[] nextTimes) = Block(state, events, each);

        ReferenceEquals(nextFirst, first).ShouldBe(!fewEvents);
        ReferenceEquals(nextProperties, properties).ShouldBe(fewEvents);
        ReferenceEquals(nextTimes, times).ShouldBe(fewEvents);
    }

    /// <summary>
    /// Compressed blocks of few events can have as many bytes as one of many events, and blocks of many events can have few. So
    /// the memory for events goes or stays without the decompressor's, and the other way round.
    /// </summary>
    [Theory]
    [InlineData(1, 6_000_000)]
    [InlineData(Many, 0)]
    public void ReadBlock_CompressedBlocksThatNeedLittleOfOneKind_GiveBackThatKindAlone(int events, int body)
    {
        bool fewEvents = events < Many;
        (int, int)[] blocks = [(Many, 300), .. Enumerable.Repeat((events, body), SpareRoom.Blocks + 1)];
        ReadState state = new();
        CaptureFileReader reader = new(CaptureFileTests.DeflatedFile(blocks), CaptureLimits.Default, state);
        reader.ReadBlock().ShouldBeTrue();
        StoredEvent first = state.Stored.Events[0];
        ReadOnlySpan<byte> before = CaptureInflaterTests.InflateAShortStream(state.Inflater);

        for (int block = 1; block < blocks.Length; block++)
        {
            reader.ReadBlock().ShouldBeTrue();
            reader.ThrowIfAtFault();
        }

        HasRoomForMany(state).ShouldBe(!fewEvents);
        ReferenceEquals(state.Stored.Events[0], first).ShouldBe(!fewEvents);
        CaptureInflaterTests.InflateAShortStream(state.Inflater).Overlaps(before).ShouldBe(fewEvents);
    }

    /// <summary>The events that come out are the same, whether memory is given back between their blocks or not.</summary>
    [Fact]
    public void ReadBlock_WhereMemoryIsGivenBack_GivesAllEvents()
    {
        ReadState state = new();
        int[] blocks = [Many, .. Enumerable.Repeat(1, SpareRoom.Blocks + 1), Many, 1];
        CaptureFileReader reader = new(CaptureFileTests.FileOfBlocks(blocks), CaptureLimits.Default, state);
        List<long> numbers = [];
        bool givenBack = false;
        while (reader.ReadBlock())
        {
            reader.ThrowIfAtFault();
            numbers.AddRange(state.Events.Select(found => found.SequenceNumber));
            givenBack |= !HasRoomForMany(state);
        }

        givenBack.ShouldBeTrue();
        numbers.ShouldBe(Enumerable.Range(1, blocks.Sum()).Select(number => (long)number));
    }

    /// <summary>The buffer for decompressed data has 64 KB at least. With a new one for each file, each would cost that.</summary>
    [Fact]
    public void ReadBlock_InTheNextDeflatedFile_NeedsNoNewBuffer()
    {
        const int Files = 10;
        CaptureHeader.Read(CaptureWindow.Whole(s_deflated), CaptureLimits.Default).Codec.ShouldBe(CaptureCodec.Deflate);
        ReadState state = new();

        long allocated = Allocations.InRounds(Files, () => ReadAll(state, s_deflated));

        allocated.ShouldBeLessThan(Files * 64 * 1024);
    }

    /// <summary>However large its blocks are, and so with no help from the count of small ones.</summary>
    [Fact]
    public void ReadBlock_InAnUncompressedFileBehindADeflatedOne_HasNoBufferForDecompressedData()
    {
        ReadState state = new();
        ReadAll(state, s_deflated);
        ReadOnlySpan<byte> before = CaptureInflaterTests.InflateAShortStream(state.Inflater);

        ReadOn(state, 1);

        CaptureInflaterTests.InflateAShortStream(state.Inflater).Overlaps(before).ShouldBeFalse();
    }

    /// <summary>What came before does not count: the memory that comes now is new.</summary>
    [Fact]
    public void Release_BehindFifteenSmallBlocks_StartsTheCountAgain()
    {
        ReadState state = AfterALargeBlock();
        for (int file = 1; file < SpareRoom.Blocks; file++)
        {
            ReadOn(state, 1);
        }

        state.Release();
        state.Events.EnsureCapacity(Many);
        ReadOn(state, 1);

        HasRoomForMany(state).ShouldBeTrue();
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, WeakReference> Fill(ReadState state)
    {
        CaptureFileReader reader = new(CaptureFileTests.FileOfBlocks(1), CaptureLimits.Default, state);
        reader.ReadBlock().ShouldBeTrue();
        state.Inflater.Inflate(new byte[] { 0x4B, 0x04, 0x02, 0x00 }, 100, out ReadOnlySpan<byte> data);
        MemoryMarshal.TryGetArray(state.Stored.Events[0].Body.ShouldNotBeNull(), out ArraySegment<byte> body);
        return new Dictionary<string, WeakReference>(StringComparer.Ordinal)
        {
            ["the event"] = new(state.Events[0]),
            ["the stored event"] = new(state.Stored.Events[0]),
            ["the body"] = new(body.Array),
        };
    }

    [Fact]
    public void Release_AfterABlock_KeepsNothingOfItButTheLastPosition()
    {
        ReadState state = new();
        Dictionary<string, WeakReference> values = Fill(state);

        state.Release();
        GC.Collect();

        values.Where(value => value.Value.IsAlive).Select(value => value.Key).ShouldBeEmpty();
        state.Events.EnsureCapacity(0).ShouldBe(0);
        state.Resolver.Last.ShouldNotBeNull().SequenceNumber.ShouldBe(1);
    }

    [Fact]
    public void Release_AfterADeflatedFile_GivesTheDecompressorsBufferBack()
    {
        ReadState state = new();
        ReadAll(state, s_deflated);
        ReadOnlySpan<byte> before = CaptureInflaterTests.InflateAShortStream(state.Inflater);

        state.Release();

        CaptureInflaterTests.InflateAShortStream(state.Inflater).Overlaps(before).ShouldBeFalse();
    }

    /// <summary>Whatever the resolver still had would make the next events cheaper than they are for a new one.</summary>
    [Fact]
    public void Release_AfterEventsOfManyProperties_GivesTheResolversMemoryBack()
    {
        (long ofNew, long ofReleased) = Allocations.WithoutCollections(() =>
        {
            long[] first = new long[Allocations.Groups];
            long[] then = new long[Allocations.Groups];
            for (int group = 0; group < Allocations.Groups; group++)
            {
                ReadState state = new();
                first[group] = EventResolverTests.CostOfLargeEvents(state.Resolver, 1);
                state.Release();
                then[group] = EventResolverTests.CostOfLargeEvents(state.Resolver, 3);
            }
            return (Allocations.Middle(first), Allocations.Middle(then));
        });

        ofReleased.ShouldBe(ofNew);
    }

    [Fact]
    public void Release_AfterALargeBlock_GivesBackWhatTheBatchHas()
    {
        ReadState state = new();
        NextFile(state, Many).ReadBlock().ShouldBeTrue();
        (StoredEvent first, int room) = UsedAgain(state);
        room.ShouldBeGreaterThanOrEqualTo(Many / 2);

        state.Release();

        NextFile(state, 1).ReadBlock().ShouldBeTrue();
        (StoredEvent next, room) = UsedAgain(state);
        next.ShouldNotBeSameAs(first);
        room.ShouldBeLessThan(100);
    }

    /// <summary>It runs while an error is on its way, and must not put another in its place.</summary>
    [Fact]
    public void Release_AfterALargeBlock_AllocatesNothing()
    {
        Queue<ReadState> states = new(Enumerable.Range(0, Allocations.Groups).Select(_ => AfterALargeBlock()));

        Allocations.InRounds(1, () => states.Dequeue().Release()).ShouldBe(0);
    }
}
