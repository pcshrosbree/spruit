using System.Collections.Concurrent;
using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Capture;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A file from storage gives what the same file gives from memory, and says why if it cannot.</summary>
[Collection(MeasuringTests.Name)]
public sealed class StorageFileReaderTests
{
    private const string Tag = "0x8D";
    private const string Name = "a.avro";

    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Allows one try for each part, unless the test says more, and notes what it hears.</summary>
    private sealed class Tries(int most = 1) : IRetryStrategy
    {
        public Action<TryResult>? InEnded { get; init; }

        public ConcurrentQueue<TryResult> Results { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries < most ? TimeSpan.Zero : null;

        public void Ended(RetryContext what, TryResult result)
        {
            Results.Enqueue(result);
            InEnded?.Invoke(result);
        }
    }

    /// <summary>What a read has come to.</summary>
    /// <param name="Events">All that came out.</param>
    /// <param name="Failure">Why storage did not go on, if that was the end.</param>
    /// <param name="Error">What was thrown.</param>
    /// <param name="Requests">What the server has seen.</param>
    private sealed record Came(
        List<string> Events,
        FileFailure? Failure,
        Exception? Error,
        IReadOnlyList<ServerRequest> Requests
    )
    {
        public IEnumerable<string> Ranges => Requests.Select(request => request.Headers["x-ms-range"]);

        public string Fault => Pieces.Written(Error as CaptureFormatException);
    }

    /// <summary>The first and the last byte that a request asks for.</summary>
    private static (long First, long Last) RangeOf(ServerRequest request)
    {
        string[] ends = request.Headers["x-ms-range"]["bytes=".Length..].Split('-');
        return (long.Parse(ends[0], CultureInfo.InvariantCulture), long.Parse(ends[1], CultureInfo.InvariantCulture));
    }

    /// <summary>The right answer to a request. If it is to break off, it has fewer bytes than it says.</summary>
    private static ServerAnswer Good(byte[] file, ServerRequest request, int? breaksAfter = null)
    {
        (long first, long last) = RangeOf(request);
        byte[] body = file[(int)first..((int)last + 1)];
        string head = string.Create(
            CultureInfo.InvariantCulture,
            $"ETag: \"{Tag}\"\r\nContent-Range: bytes {first}-{last}/{file.Length}\r\nContent-Length: {body.Length}\r\n"
        );
        return new ServerAnswer(
            206,
            [body[..(breaksAfter ?? body.Length)]],
            head,
            GivesLength: false,
            KeepsOpen: breaksAfter is null
        );
    }

    /// <summary>Reads a file to its end, as a loop does.</summary>
    /// <param name="file">What the listing says is there.</param>
    /// <param name="part">The size of a part.</param>
    /// <param name="answer">Gets the request and its number, from one on. Null for a server without a fault.</param>
    /// <param name="limits">The limits of the read.</param>
    /// <param name="strategy">Null for one try.</param>
    /// <param name="stop">The program's token.</param>
    /// <param name="afterEach">Runs after each event that comes out.</param>
    /// <param name="state">What the read keeps, for a test that looks at it.</param>
    /// <param name="limit">For each part with all its tries.</param>
    /// <param name="around">A layer for faults.</param>
    private static async Task<Came> ReadAsync(
        byte[] file,
        int part,
        Func<ServerRequest, int, ServerAnswer?>? answer = null,
        CaptureLimits? limits = null,
        IRetryStrategy? strategy = null,
        CancellationToken? stop = null,
        Action? afterEach = null,
        ReadState? state = null,
        TimeSpan? limit = null,
        Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? around = null
    )
    {
        int number = 0;
        await using StorageServer server = new(request =>
            answer is null ? Good(file, request) : answer(request, Interlocked.Increment(ref number))
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        PartSource source = new(container, strategy ?? new Tries(), new StorageMemory(), limit, TimeProvider.System)
        {
            Around = around,
        };
        StoredFile stored = new(Name, container.AddressOf(Name).ShouldNotBeNull(), Tag, file.Length);
        StorageFileReader reader = new(
            source,
            stored,
            limits ?? CaptureLimits.Default,
            state ?? new ReadState(),
            stop ?? Cancel,
            part
        );
        List<string> events = [];
        Exception? error = await Record.ExceptionAsync(() =>
            LoopAsync(reader, events, afterEach).WaitAsync(s_longEnough, Cancel)
        );
        // Each of them: another version's bytes must not come.
        server.Requests.ShouldAllBe(request => request.Headers["If-Match"] == $"\"{Tag}\"");
        return new Came(events, reader.Failure, error, server.Requests);
    }

    private static async Task LoopAsync(StorageFileReader reader, List<string> events, Action? afterEach)
    {
        if (!await reader.OpenAsync())
        {
            return;
        }
        while (await reader.ReadBlockAsync() is FileStep.Block)
        {
            foreach (EventHubsEvent found in reader.Events)
            {
                events.Add(Loop.AllOf(found));
                afterEach?.Invoke();
            }
            reader.ThrowIfAtFault();
        }
    }

    /// <summary>The same loop over a file in memory.</summary>
    private static (List<string> Events, string Fault) FromMemory(byte[] file, CaptureLimits? limits = null)
    {
        List<string> events = [];
        try
        {
            CaptureFileReader reader = new(file, limits ?? CaptureLimits.Default, new ReadState());
            while (reader.ReadBlock())
            {
                events.AddRange(reader.Events.Select(Loop.AllOf));
                reader.ThrowIfAtFault();
            }
            return (events, Pieces.Written(null));
        }
        catch (CaptureFormatException fault)
        {
            fault.SetFile(Name);
            return (events, Pieces.Written(fault));
        }
    }

    /// <summary>Three blocks: the events 1 and 2, 3 and 4, 5 and 6.</summary>
    private static byte[] ThreeBlocks => CaptureFileTests.FileOfBlocks(2, 2, 2);

    /// <summary>Where each block of a sound file ends.</summary>
    private static List<int> EndsOfBlocks(byte[] file)
    {
        CaptureWindow whole = CaptureWindow.Whole(file);
        CaptureHeader header = CaptureHeader.Read(whole, CaptureLimits.Default);
        CaptureBlocks blocks = new(header, CaptureLimits.Default, new CaptureInflater());
        List<int> ends = [];
        while (blocks.TryRead(whole, out CaptureBlock block))
        {
            blocks.Pass(block.After);
            ends.Add((int)block.After.Offset);
        }
        return ends;
    }

    /// <summary>With parts of the real size, and with small ones that cut headers and blocks at many places.</summary>
    [Theory]
    [InlineData(StorageFileReader.PartBytes)]
    [InlineData(64)]
    [InlineData(7)]
    public async Task Read_EachSharedFile_GivesWhatMemoryGives(int part)
    {
        foreach (string name in SharedCaseTests.Files().Select(row => row.Data))
        {
            (byte[] file, CaptureLimits limits) = SharedCaseTests.FileAndLimits(name);
            if (part < 64 && file.Length > 2_000)
            {
                // Thousands of requests, which show nothing that the shorter files do not.
                continue;
            }
            (List<string> events, string fault) = FromMemory(file, limits);

            Came came = await ReadAsync(file, part, limits: limits);

            came.Events.ShouldBe(events, name);
            came.Fault.ShouldBe(fault, name);
            came.Failure.ShouldBeNull(name);
        }
    }

    /// <summary>Such a file is cut off before its header. There is no byte to ask for.</summary>
    [Fact]
    public async Task Read_AnEmptyFile_IsDamagedWithoutARequest()
    {
        Came came = await ReadAsync([], StorageFileReader.PartBytes);

        came.Fault.ShouldBe(FromMemory([]).Fault);
        came.Error.ShouldBeOfType<CaptureFormatException>();
        came.Requests.ShouldBeEmpty();
    }

    /// <summary>The state goes on from file to file. So an error in the second one still says which event came out last.</summary>
    [Fact]
    public async Task Read_TheNextFilesHeaderIsDamaged_NamesTheLastEventOfTheFileBefore()
    {
        ReadState state = new();
        (await ReadAsync(ThreeBlocks, StorageFileReader.PartBytes, state: state)).Events.Count.ShouldBe(6);

        Came came = await ReadAsync("no Avro file"u8.ToArray(), StorageFileReader.PartBytes, state: state);

        came.Error.ShouldBeOfType<CaptureFormatException>().LastSequenceNumber.ShouldBe(6);
    }

    /// <summary>What the strategy threw, or a lack of memory, goes before a cancellation that has come as well.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Of_CancelledToo_IsTheStrategysExceptionOrTheLackOfMemory(bool hasThrown)
    {
        InvalidOperationException thrown = new("made up");
        RequestEnd end = new(
            hasThrown ? RequestEndReason.StrategyThrew : RequestEndReason.Answered,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null,
            hasThrown ? thrown : null
        );
        PartResult failed = new(
            new RequestResult<StorageAnswer<int>>(
                end,
                hasThrown ? default : new StorageAnswer<int>(AnswerFault.NoMemory, head: null)
            ),
            BytesFromTheStart: 0,
            default
        );

        Exception came = Should.Throw<Exception>(() =>
            FileFailure.Of(failed, last: null, new CancellationToken(canceled: true))
        );

        came.GetType().ShouldBe(hasThrown ? typeof(InvalidOperationException) : typeof(OutOfMemoryException));
    }

    /// <summary>The parts follow each other, and nothing behind the end is asked for.</summary>
    [Fact]
    public async Task Read_AWholeFile_AsksForEachPartOnce()
    {
        const int Part = 500;
        byte[] file = ThreeBlocks;

        Came came = await ReadAsync(file, Part);

        came.Error.ShouldBeNull();
        came.Events.Count.ShouldBe(6);
        came.Ranges.ShouldBe(
            Enumerable
                .Range(0, (file.Length + Part - 1) / Part)
                .Select(number => $"bytes={number * Part}-{Math.Min((number + 1) * Part, file.Length) - 1}")
        );
    }

    /// <summary>The bytes before the first missing one count. What needs more ends the read, and there is no further request.</summary>
    [Fact]
    public async Task Read_APartBreaksOffBehindABlock_GivesThatBlockAndEndsWithTheFailure()
    {
        byte[] file = ThreeBlocks;
        int second = EndsOfBlocks(file)[1];

        Came came = await ReadAsync(file, file.Length, (request, _) => Good(file, request, breaksAfter: second + 3));

        came.Error.ShouldBeNull();
        came.Events.ShouldBe(FromMemory(file).Events.Take(4));
        FileFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.End.LastFailure).ShouldBe((FileFailureKind.RequestFailed, RetryFailure.BrokenOff));
        failure.LastSequenceNumber.ShouldBe(4);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>Only the listed length says where the file ends, and not a transfer that ends between two blocks.</summary>
    [Fact]
    public async Task Read_APartBreaksOffJustBetweenTwoBlocks_IsNoEndOfTheFile()
    {
        byte[] file = ThreeBlocks;
        int second = EndsOfBlocks(file)[1];

        Came came = await ReadAsync(file, file.Length, (request, _) => Good(file, request, breaksAfter: second));

        came.Events.Count.ShouldBe(4);
        came.Failure.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.RequestFailed);
    }

    /// <summary>CAP-36: a fault in bytes that are there comes before the failure behind them.</summary>
    [Fact]
    public async Task Read_AFaultBeforeTheFailure_IsTheError()
    {
        byte[] file = ThreeBlocks;
        int first = EndsOfBlocks(file)[0];
        // The marker behind the first block.
        file[first - 1] ^= 1;

        Came came = await ReadAsync(file, file.Length, (request, _) => Good(file, request, breaksAfter: first + 1));

        came.Error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.BadSyncMarker);
        came.Fault.ShouldBe(FromMemory(file).Fault);
        came.Failure.ShouldBeNull();
    }

    /// <summary>Another try asks only for what is missing, and the strategy hears of each part anew.</summary>
    [Fact]
    public async Task Read_AFurtherTryBringsTheRest_GivesAll()
    {
        byte[] file = ThreeBlocks;
        Tries strategy = new(most: 2);

        Came came = await ReadAsync(
            file,
            file.Length,
            (request, number) => Good(file, request, breaksAfter: number == 1 ? 100 : null),
            strategy: strategy
        );

        came.Events.ShouldBe(FromMemory(file).Events);
        (came.Error, came.Failure).ShouldBe((null, null));
        came.Ranges.ShouldBe([$"bytes=0-{file.Length - 1}", $"bytes=100-{file.Length - 1}"]);
        strategy.Results.Count.ShouldBe(2);
    }

    /// <summary>Each kind of failure, once for the first part, so that nothing has come, and once for a later one.</summary>
    [Theory]
    [InlineData(403, "AuthorizationPermissionMismatch", 1, nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(403, "AuthorizationPermissionMismatch", 2, nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(409, "BlobArchived", 1, nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(412, "ConditionNotMet", 1, nameof(FileFailureKind.Changed))]
    [InlineData(412, "ConditionNotMet", 2, nameof(FileFailureKind.Changed))]
    [InlineData(404, "BlobNotFound", 1, nameof(FileFailureKind.Gone))]
    [InlineData(404, "BlobNotFound", 2, nameof(FileFailureKind.Gone))]
    [InlineData(503, "ServerBusy", 1, nameof(FileFailureKind.RequestFailed))]
    public async Task Read_StorageRefusesAPart_SaysWhatHasToHappen(int status, string code, int refused, string kind)
    {
        byte[] file = ThreeBlocks;
        int part = EndsOfBlocks(file)[0];

        Came came = await ReadAsync(file, part, (request, number) =>
            number < refused ? Good(file, request) : ServerAnswer.Of(status, headers: $"x-ms-error-code: {code}\r\n")
        );

        came.Error.ShouldBeNull();
        FileFailure failure = came.Failure.ShouldNotBeNull();
        failure.Kind.ToString().ShouldBe(kind);
        failure.Head.ShouldNotBeNull().Status.ShouldBe(status);
        failure.LastSequenceNumber.ShouldBe(refused == 1 ? null : 2);
        came.Events.Count.ShouldBe(refused == 1 ? 0 : 2);
        came.Requests.Count.ShouldBe(refused);
    }

    /// <summary>The program cancels while the rest of a block is on its way, and the bytes complete it. That block comes out first.</summary>
    [Fact]
    public async Task Read_CancelledDuringARequestThatCompletesABlock_GivesThatBlockFirst()
    {
        byte[] file = ThreeBlocks;
        // The first part has the header and the beginning of the first block.
        int part = EndsOfBlocks(file)[0] - 10;
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        int heard = 0;
        Tries strategy = new()
        {
            InEnded = _ =>
            {
                if (++heard == 2)
                {
                    program.Cancel();
                }
            },
        };

        Came came = await ReadAsync(
            file,
            part,
            (request, number) => Good(file, request, breaksAfter: number == 2 ? 11 : null),
            strategy: strategy,
            stop: program.Token
        );

        came.Events.ShouldBe(FromMemory(file).Events.Take(2));
        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Failure.ShouldBeNull();
    }

    /// <summary>The header and the first block are there. But the block was not begun when the program cancelled.</summary>
    [Fact]
    public async Task Read_CancelledDuringTheRequestForTheHeader_BeginsNoBlock()
    {
        byte[] file = ThreeBlocks;
        int first = EndsOfBlocks(file)[0];
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        Tries strategy = new() { InEnded = _ => program.Cancel() };

        Came came = await ReadAsync(
            file,
            file.Length,
            (request, _) => Good(file, request, breaksAfter: first + 1),
            strategy: strategy,
            stop: program.Token
        );

        came.Events.ShouldBeEmpty();
        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Failure.ShouldBeNull();
    }

    /// <summary>Before each block, also if its bytes are there. The block isn't begun.</summary>
    [Fact]
    public async Task Read_CancelledBetweenTwoBlocks_EndsBeforeTheNextOne()
    {
        byte[] file = ThreeBlocks;
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        Came came = await ReadAsync(file, file.Length, stop: program.Token, afterEach: program.Cancel);

        came.Events.Count.ShouldBe(2);
        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
    }

    /// <summary>Nothing goes out. An empty file needs no request, and its fault isn't told either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_CancelledBeforeItBegins_AsksForNothing(bool isEmpty)
    {
        Came came = await ReadAsync(isEmpty ? [] : ThreeBlocks, 100, stop: new CancellationToken(canceled: true));

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Requests.ShouldBeEmpty();
    }

    /// <summary>A refusal has come, and then the program cancels. It hears that it has cancelled, and of no failure.</summary>
    [Theory]
    [InlineData(403, "")]
    [InlineData(401, "")]
    [InlineData(206, "ETag: \"0x8E\"\r\nContent-Range: bytes 0-99/1000\r\n")]
    public async Task Read_CancelledAfterARefusal_IsCancelled(int status, string headers)
    {
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        Tries strategy = new() { InEnded = _ => program.Cancel() };

        Came came = await ReadAsync(
            ThreeBlocks,
            100,
            (_, _) => ServerAnswer.Of(status, headers: headers),
            strategy: strategy,
            stop: program.Token
        );

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Failure.ShouldBeNull();
    }

    /// <summary>
    /// The strategy throws when it hears of a good answer. That answer's bytes don't count, and what the program threw comes out as it is.
    /// </summary>
    [Fact]
    public async Task Read_TheStrategyThrows_ThatComesOut()
    {
        byte[] file = ThreeBlocks;
        int part = EndsOfBlocks(file)[0];
        InvalidOperationException thrown = new("made up");
        int heard = 0;
        Tries strategy = new()
        {
            InEnded = _ =>
            {
                if (++heard == 2)
                {
                    throw thrown;
                }
            },
        };

        Came came = await ReadAsync(file, part, strategy: strategy);

        came.Error.ShouldBeSameAs(thrown);
        came.Events.Count.ShouldBe(2);
        came.Failure.ShouldBeNull();
    }

    /// <summary>A lack of memory in a try is no failure of storage.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Of_NoMemory_Throws(bool isOfTheToken)
    {
        RequestEnd end = new(
            isOfTheToken ? RequestEndReason.NoToken : RequestEndReason.Answered,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null
        );
        PartResult failed = new(
            new RequestResult<StorageAnswer<int>>(
                end,
                isOfTheToken ? default : new StorageAnswer<int>(AnswerFault.NoMemory, head: null)
            ),
            BytesFromTheStart: 0,
            new TokenResult(!isOfTheToken, Fault: isOfTheToken ? AnswerFault.NoMemory : null)
        );

        Should.Throw<OutOfMemoryException>(() => FileFailure.Of(failed, last: null, Cancel));
    }

    /// <summary>
    /// The strategy cancels and throws when it hears that the first part broke off, and the header is there. The program gets the exception, and no other block is
    /// begun (decision 0104, points 1 and 7). It makes no difference whether the block's bytes are there.
    /// </summary>
    [Theory]
    [InlineData(-3)]
    [InlineData(3)]
    public async Task Read_TheStrategyThrowsAndHasCancelled_ItsExceptionStays(int behindTheFirstBlock)
    {
        byte[] file = ThreeBlocks;
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        InvalidOperationException thrown = new("made up");
        Tries strategy = new()
        {
            InEnded = _ =>
            {
                program.Cancel();
                throw thrown;
            },
        };

        Came came = await ReadAsync(
            file,
            file.Length,
            (request, _) => Good(file, request, breaksAfter: EndsOfBlocks(file)[0] + behindTheFirstBlock),
            strategy: strategy,
            stop: program.Token
        );

        came.Error.ShouldBeSameAs(thrown);
        came.Events.ShouldBeEmpty();
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>A bad event behind a good one: the good one comes out, then the error, also if the next request would fail.</summary>
    [Fact]
    public async Task Read_AnEventThatCannotBeUsed_IsTheErrorAlsoWithAFailureBehindIt()
    {
        // The third number does not rise.
        byte[] file = CaptureFileTests.FileOfNumbers([1, 2, 2], [4, 5]);
        int first = EndsOfBlocks(file)[0];

        Came came = await ReadAsync(file, file.Length, (request, _) => Good(file, request, breaksAfter: first + 1));

        came.Events.Count.ShouldBe(2);
        came.Fault.ShouldBe(FromMemory(file).Fault);
        came.Error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.SequenceNumberNotRising);
        came.Failure.ShouldBeNull();
    }

    /// <summary>While the next part is on its way, the events of the last block are held no more.</summary>
    [Fact]
    public async Task Read_WhileItWaitsForTheNextPart_HasLetGoOfTheLastEvents()
    {
        byte[] file = ThreeBlocks;
        ReadState state = new();
        ConcurrentQueue<int> held = [];

        await ReadAsync(
            file,
            EndsOfBlocks(file)[0],
            (request, _) =>
            {
                held.Enqueue(state.Events.Count);
                return Good(file, request);
            },
            state: state
        );

        held.Count.ShouldBeGreaterThan(1);
        held.ShouldAllBe(count => count == 0);
    }

    /// <summary>The block says that it is long, and then the request fails. No room is made for what does not come.</summary>
    [Fact]
    public async Task Read_AFailureBeforeALongBlock_MakesNoRoomForIt()
    {
        const int Long = 40_000_000;
        // Its header is that of a sound file.
        byte[] sound = ThreeBlocks;
        int header = (int)CaptureHeader.Read(CaptureWindow.Whole(sound), CaptureLimits.Default).End;
        byte[] file = [.. sound[..header], .. AvroBytes.Block(1, new byte[Long])];
        int part = header + 100;

        long before = GC.GetTotalAllocatedBytes(precise: true);
        Came came = await ReadAsync(file, part, (request, _) => Good(file, request, breaksAfter: part - 50));
        long made = GC.GetTotalAllocatedBytes(precise: true) - before;

        came.Failure.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.RequestFailed);
        made.ShouldBeLessThan(Long / 2);
    }

    /// <summary>The layer for faults meets the first try of the first part. The next try mends it.</summary>
    [Theory]
    [InlineData(RequestFault.Refuse, 1)]
    [InlineData(RequestFault.CutOff, 2)]
    public async Task Read_ATryIsRefusedOrCutOff_TheNextOneGivesTheRest(RequestFault fault, int requests)
    {
        byte[] file = ThreeBlocks;

        Came came = await ReadAsync(
            file,
            file.Length,
            strategy: new Tries(most: 2),
            around: work => new RequestFaultLayer<int>(work, fault) { CutsAfter = 100 }
        );

        came.Events.ShouldBe(FromMemory(file).Events);
        (came.Error, came.Failure).ShouldBe((null, null));
        came.Requests.Count.ShouldBe(requests);
    }

    /// <summary>A try that is held back, or whose answer is lost, ends with the limit. No event has come out.</summary>
    [Theory]
    [InlineData(RequestFault.Delay)]
    [InlineData(RequestFault.LoseReply)]
    public async Task Read_ATryIsHeldBackOrItsAnswerLost_EndsWithTheLimit(RequestFault fault)
    {
        Came came = await ReadAsync(
            ThreeBlocks,
            100,
            limit: TimeSpan.FromMilliseconds(300),
            around: work => new RequestFaultLayer<int>(work, fault)
        );

        came.Events.ShouldBeEmpty();
        FileFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.End.Reason).ShouldBe((FileFailureKind.RequestFailed, RequestEndReason.TimeIsUp));
    }

    /// <summary>A file of no byte needs no request to be refused.</summary>
    [Fact]
    public async Task Read_AnEmptyFile_IsRefusedWithoutARequest()
    {
        Came came = await ReadAsync([], 100);

        came.Fault.ShouldBe(FromMemory([]).Fault);
        came.Requests.ShouldBeEmpty();
    }
}
