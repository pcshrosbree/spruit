using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the window asks for if a file comes in parts, as from storage. How it plans for a disk is in
/// <see cref="LocalFileReaderTests"/>.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class FileWindowTests
{
    private const int Part = 1000;

    /// <summary>A block of one record. The window looks at the framing alone.</summary>
    private static byte[] BlockOf(int body) => Block(1, new byte[body]);

    private static byte[] FileOf(params byte[][] blocks) =>
        [.. Header(Entry(SchemaKey, "{}"), Entry(CodecKey, "null")), .. blocks.SelectMany(block => block)];

    /// <summary>Goes through a whole file, and gives what each request asked for and what the decoder needed at that moment.</summary>
    private static List<(long Place, int Asked, long Needed)> Requests(byte[] file, CaptureLimits limits, int part)
    {
        List<(long Place, int Asked, long Needed)> requests = [];
        FileWindow window = new(file.Length, limits, part);
        // The decoder's own answer, from a second one that is asked beside the window's.
        CaptureHeaderNeeds header = new(limits);
        while (window.NeedsHeader())
        {
            Bring(header.Next(window.Bytes));
        }
        CaptureBlocks blocks = new(CaptureHeader.Read(window.Bytes, limits), limits, new CaptureInflater());
        while (true)
        {
            while (window.NeedsBlock(blocks))
            {
                Bring(blocks.Needs(window.Bytes));
            }
            if (!blocks.TryRead(window.Bytes, out CaptureBlock block))
            {
                return requests;
            }
            blocks.Pass(block.After);
        }

        void Bring(long? needed)
        {
            requests.Add((window.Place, window.Room.Length, needed.ShouldNotBeNull()));
            file.AsSpan((int)window.Place, window.Room.Length).CopyTo(window.Room.Span);
            window.Add(window.Room.Length);
        }
    }

    /// <summary>A block that needs more than one part comes in several requests, and none of them is longer than a part.</summary>
    [Fact]
    public void NeedsBlock_ABlockOfSeveralParts_AsksForOnePartAtATime()
    {
        byte[] file = FileOf(BlockOf(10 * Part), BlockOf(10));

        List<(long Place, int Asked, long Needed)> requests = Requests(file, CaptureLimits.Default, Part);

        requests
            .Select(request => (request.Place, request.Asked))
            .ShouldBe(
                Enumerable
                    .Range(0, (file.Length + Part - 1) / Part)
                    .Select(number => ((long)number * Part, Math.Min(Part, file.Length - (number * Part))))
            );
    }

    /// <summary>A header asks for its bytes in many small steps. Each of them would be a request if the window did not take whole parts.</summary>
    [Fact]
    public void NeedsHeader_ManySmallEntries_AsksForWholeParts()
    {
        byte[] header = Header([
            Entry(SchemaKey, "{}"),
            Entry(CodecKey, "null"),
            .. Enumerable.Range(0, 60).Select(number => Entry($"{number}", new byte[90])),
        ]);
        byte[] file = [.. header, .. BlockOf(10)];

        List<(long Place, int Asked, long Needed)> requests = Requests(file, CaptureLimits.Default, Part);

        requests.Count.ShouldBe((file.Length + Part - 1) / Part);
    }

    /// <summary>If the needed bytes are whole parts already, there is no further one behind them. Its room would be made for nothing.</summary>
    [Fact]
    public void NeedsHeader_WholePartsAreNeeded_PlansNoneBehindThem()
    {
        // The first look at a file is for the bytes that it starts with.
        FileWindow window = new(1000, CaptureLimits.Default, Magic.Length);

        window.NeedsHeader().ShouldBeTrue();

        window.IsAhead.ShouldBeFalse();
        window.Room.Length.ShouldBe(Magic.Length);
    }

    /// <summary>CAP-35: a request never ends farther behind what is needed than the limit for one stored block.</summary>
    [Fact]
    public void NeedsHeaderAndNeedsBlock_ASmallLimitForABlock_EndARequestSooner()
    {
        const int Limit = 200;
        byte[] file = FileOf([.. Enumerable.Repeat(BlockOf(150), 40)]);

        List<(long Place, int Asked, long Needed)> requests = Requests(
            file,
            CaptureLimits.Default with
            {
                MaxBlockBytes = Limit,
            },
            Part
        );

        requests.ShouldAllBe(request => request.Place + request.Asked == Math.Min(request.Needed + Limit, file.Length));
        requests.Count.ShouldBeGreaterThan(5);
    }

    /// <summary>Whatever the sizes are: the requests follow each other, and each brings something that is needed.</summary>
    [Fact]
    public void Requests_AnyFileAndPart_CoverTheFileOnce() =>
        Gen.Select(Gen.Int[10, 700].Array[1, 8], Gen.Int[1, 900], Gen.Int[700, 2000])
            .Sample(
                (bodies, part, limit) =>
                {
                    byte[] file = FileOf([.. bodies.Select(BlockOf)]);
                    long place = 0;
                    foreach (
                        (long from, int asked, long needed) in Requests(
                            file,
                            CaptureLimits.Default with
                            {
                                MaxBlockBytes = limit,
                            },
                            part
                        )
                    )
                    {
                        from.ShouldBe(place);
                        asked.ShouldBeInRange(1, part);
                        needed.ShouldBeGreaterThan(from);
                        // Nothing is left out that a request of this size could have brought.
                        asked.ShouldBe((int)Math.Min(part, Math.Min(needed + limit, file.Length) - from));
                        place += asked;
                    }
                    place.ShouldBe(file.Length);
                }
            );

    /// <summary>A plan that is longer than the longest array would fail, although the block itself has room.</summary>
    [Theory]
    [InlineData(0, 4096)]
    [InlineData(4096, 4096)]
    [InlineData(5000, 4096)]
    [InlineData(1, 1)]
    public void Ahead_ABlockNearTheLongestArray_StaysWithinIt(int free, int most)
    {
        const long From = 1L << 40;
        long needed = From + Array.MaxLength - free;

        FileWindow.Ahead(wanted: 4096, most: int.MaxValue, needed, From, long.MaxValue).ShouldBe(Math.Min(free, most));
    }

    /// <summary>The needed bytes alone are more than an array can hold. That is for whoever makes the array to report.</summary>
    [Fact]
    public void Ahead_MoreNeededThanTheLongestArray_IsNothing() =>
        FileWindow.Ahead(wanted: 4096, most: int.MaxValue, needed: int.MaxValue, from: 0, long.MaxValue).ShouldBe(0);

    /// <summary>At the largest length that a listing can name, no sum may overflow.</summary>
    [Fact]
    public void Ahead_AtTheLargestLength_EndsWithTheFile() =>
        FileWindow
            .Ahead(
                wanted: 4096,
                most: int.MaxValue,
                needed: long.MaxValue - 7,
                from: long.MaxValue - 100,
                long.MaxValue
            )
            .ShouldBe(7);

    /// <summary>After a request that has failed, nothing more is planned, and no memory is made for what does not come.</summary>
    [Fact]
    public void NeedsBlock_AfterPlanNoMore_MakesNoRoom()
    {
        const int Large = 50_000_000;
        // Its framing says how long it is, and the rest of it does not come.
        byte[] there = [.. FileOf(), .. BlockOf(Large).AsSpan(0, 5)];

        long made = LeastMadeBy(() =>
        {
            FileWindow window = Fed(there, there.Length + Large + 100);
            CaptureBlocks blocks = new(
                CaptureHeader.Read(window.Bytes, CaptureLimits.Default),
                CaptureLimits.Default,
                new CaptureInflater()
            );
            window.PlanNoMore();
            return () => window.NeedsBlock(blocks);
        });

        made.ShouldBeLessThan(Part);
    }

    /// <summary>The same for a header.</summary>
    [Fact]
    public void NeedsHeader_AfterPlanNoMore_MakesNoRoom()
    {
        CaptureLimits limits = CaptureLimits.Default with { MaxMetadataEntryBytes = int.MaxValue };
        const int Large = 50_000_000;
        byte[] there = Header(Entry(SchemaKey, new byte[Large]))[..30];

        long made = LeastMadeBy(() =>
        {
            FileWindow window = new(there.Length + Large, limits, there.Length);
            window.NeedsHeader().ShouldBeTrue();
            there.CopyTo(window.Room);
            window.Add(there.Length);
            window.PlanNoMore();
            return window.NeedsHeader;
        });

        made.ShouldBeLessThan(Part);
    }

    /// <summary>
    /// The least memory that a look takes in several rounds, and it always has to say that something is missing. In a single round, the runtime can take some for itself on
    /// this thread. A window that has made room once needs none the next time, so each round has a new one.
    /// </summary>
    /// <param name="fresh">Makes a window that plans no more, and gives the look at it.</param>
    private static long LeastMadeBy(Func<Func<bool>> fresh)
    {
        const int Rounds = 5;
        long least = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            Func<bool> look = fresh();
            long before = GC.GetAllocatedBytesForCurrentThread();
            bool isMissing = look();
            long made = GC.GetAllocatedBytesForCurrentThread() - before;
            isMissing.ShouldBeTrue();
            least = Math.Min(least, made);
        }
        return least;
    }

    /// <summary>What is there is still enough for the block that it holds.</summary>
    [Fact]
    public void NeedsBlock_AfterPlanNoMore_StillFindsABlockThatIsThere()
    {
        byte[] there = FileOf(BlockOf(20));
        FileWindow window = Fed(there, there.Length + 500);
        CaptureBlocks blocks = new(
            CaptureHeader.Read(window.Bytes, CaptureLimits.Default),
            CaptureLimits.Default,
            new CaptureInflater()
        );
        window.PlanNoMore();

        window.NeedsBlock(blocks).ShouldBeFalse();
        blocks.TryRead(window.Bytes, out CaptureBlock block).ShouldBeTrue();
        blocks.Pass(block.After);
        window.NeedsBlock(blocks).ShouldBeTrue();
    }

    /// <summary>A window that holds these first bytes of a file, from one part of just that length.</summary>
    private static FileWindow Fed(byte[] there, long fileLength)
    {
        FileWindow window = new(fileLength, CaptureLimits.Default, there.Length);
        window.NeedsHeader().ShouldBeTrue();
        there.CopyTo(window.Room);
        window.Add(there.Length);
        window.NeedsHeader().ShouldBeFalse();
        return window;
    }
}
