using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The asynchronous read of a local file: when it waits, when it gives up, and what it leaves behind. That it gives the same events and
/// errors as the plain read is shown here too, for the shared files.
/// </summary>
public sealed class AsyncFileReaderTests
{
    private const string Name = "/files/events.avro";

    /// <summary>The limit for a step here, by the clock of the test.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The real clock bounds each wait, in case the reader hangs. On a busy machine, the test can wait many seconds for a thread of
    /// the pool.
    /// </summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private readonly SetClock _clock = new();
    private readonly PendingReads _pending = new();

    private static CancellationToken OfTest => TestContext.Current.CancellationToken;

    private static LoopTokens TokensOf(CancellationToken ofCall) => new(ofCall, CancellationToken.None);

    private static byte[] FileOf(params byte[][] blocks)
    {
        string schema = CaptureHeader
            .Read(
                CaptureWindow.Whole(File.ReadAllBytes(Shared("stream/hole-between-two-blocks/blobs/events.avro"))),
                CaptureLimits.Default
            )
            .Schema;
        return [.. Header(Entry(SchemaKey, schema), Entry(CodecKey, "null")), .. blocks.SelectMany(block => block)];
    }

    /// <summary>A file of two blocks. The second is larger than what is read ahead, so it takes reads of its own.</summary>
    private static byte[] TwoBlocks()
    {
        StoredEvent large = StoredEvents.Sample(2);
        large.Body = new byte[200_000];
        return FileOf(Block(1, StoredEvents.Record(StoredEvents.Sample(1))), Block(1, StoredEvents.Record(large)));
    }

    private static string Shared(string name) => Path.Combine(AppContext.BaseDirectory, "testdata", name);

    private IAsyncEnumerable<EventHubsEvent> ReadAsync(Held held, CancellationToken cancellationToken = default) =>
        ReadAsync(held, Name, cancellationToken);

    private IAsyncEnumerable<EventHubsEvent> ReadAsync(Held held, string name, CancellationToken cancellationToken) =>
        CaptureFile.ReadEventsFromFileAsync(
            new HeldDisk(held),
            name,
            CaptureLimits.Default,
            new StepLimit(s_limit, _clock),
            _pending,
            cancellationToken,
            CancellationToken.None
        );

    /// <summary>A program's loop: the events that came out, and the error that ended it.</summary>
    private static async Task<(List<long> Numbers, Exception? Error)> RunAsync(
        IAsyncEnumerable<EventHubsEvent> events,
        int leaveAfter = int.MaxValue,
        CancellationTokenSource? ofLoop = null,
        Func<Task>? afterEach = null
    )
    {
        List<long> numbers = [];
        Exception? error = null;
        await InTimeAsync(async () =>
            error = await Record.ExceptionAsync(async () =>
            {
                await foreach (EventHubsEvent found in events.WithCancellation(ofLoop?.Token ?? CancellationToken.None))
                {
                    numbers.Add(found.SequenceNumber);
                    if (afterEach is not null)
                    {
                        await afterEach();
                    }
                    if (numbers.Count == leaveAfter)
                    {
                        break;
                    }
                }
            })
        );
        return (numbers, error);
    }

    /// <summary>On another thread, so that the limit holds too if a step wrongly runs on the caller's.</summary>
    private static async Task InTimeAsync(Func<Task> work) =>
        await Task.Run(work, OfTest).WaitAsync(s_longEnough, OfTest);

    private static async Task UntilAsync(Func<bool> isSo)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(OfTest);
        limit.CancelAfter(s_longEnough);
        while (!isSo())
        {
            limit.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    /// <summary>After what hung has come back, the file is closed and the loop counts no more.</summary>
    private async Task LeavesNothingAsync(Held held)
    {
        held.LetGo();
        await UntilAsync(() => _pending.Count == 0);
        held.Open.ShouldBe(0);
    }

    private static (List<string> Events, Exception? Error) Plain(string path) =>
        Loop.Run(CaptureFile.ReadEventsFromFile(path), Loop.AllOf);

    private static string AllOf(Exception? error) =>
        error is CaptureFormatException fault
            ? $"{Pieces.Written(fault)}, {fault.FileName}, {fault.SequenceNumber}, {fault.LastSequenceNumber}"
            : $"{error?.GetType()}: {error?.Message}";

    public static TheoryData<string> SharedFiles =>
        [
            .. Directory
                .GetFiles(Shared("."), "*.avro", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(Shared("."), path)),
        ];

    [Theory]
    [MemberData(nameof(SharedFiles))]
    public async Task ReadEventsFromFileAsync_EverySharedFile_GivesWhatThePlainCallGives(string file)
    {
        List<string> found = [];
        Exception? error = null;

        await InTimeAsync(async () =>
            error = await Record.ExceptionAsync(async () =>
            {
                await foreach (EventHubsEvent one in CaptureFile.ReadEventsFromFileAsync(Shared(file), OfTest))
                {
                    found.Add(Loop.AllOf(one));
                }
            })
        );

        (List<string> plain, Exception? plainError) = Plain(Shared(file));
        found.ShouldBe(plain);
        AllOf(error).ShouldBe(AllOf(plainError));
    }

    /// <summary>The same window says what to read, so the disk gets the same calls.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_ADiskThatFailsAhead_GetsTheCallsOfThePlainRead(bool isForWantOfARight)
    {
        byte[] file = TwoBlocks();
        Exception failure = isForWantOfARight ? new UnauthorizedAccessException() : new IOException(Told.Fails);
        Told plain = new(file)
        {
            FailsFrom = 2000,
            AtMost = 100,
            Failure = failure,
        };
        Told told = new(file)
        {
            FailsFrom = 2000,
            AtMost = 100,
            Failure = failure,
        };

        (List<long> numbers, Exception? error) = await RunAsync(ReadAsync(new Held(told), OfTest));

        (List<long> plainNumbers, Exception? plainError) = Loop.Run(
            CaptureFile.ReadEventsFromFile(new ToldDisk(plain), Name, CaptureLimits.Default),
            found => found.SequenceNumber
        );
        numbers.ShouldBe([1], "the block before the failure");
        numbers.ShouldBe(plainNumbers);
        error.ShouldBeSameAs(failure);
        plainError.ShouldBeSameAs(failure);
        told.Reads.ShouldBe(plain.Reads);
        told.Reads.Count.ShouldBeGreaterThan(10);
    }

    /// <summary>The first read asks for more than the four bytes that are needed. That it brings none is no failure ahead.</summary>
    [Fact]
    public async Task Read_NoBytesFromAReadThatAlsoAsksAhead_IsAChange()
    {
        int length = TwoBlocks().Length;
        Told told = new([]) { Length = length };

        (_, Exception? error) = await RunAsync(ReadAsync(new Held(told), OfTest));

        error.ShouldBeOfType<IOException>().Message.ShouldBe(FileWindow.Changed().Message);
        told.Reads.ShouldHaveSingleItem().Asked.ShouldBeGreaterThan(4);
    }

    /// <summary>What a program must not wait for, step by step: how often it comes, and what the error calls it.</summary>
    public static TheoryData<int, int, string> Steps =>
        new()
        {
            { (int)DiskStep.Open, 0, "Opening the file" },
            { (int)DiskStep.GetLength, 0, "Asking for the length of the file" },
            { (int)DiskStep.Read, 0, "A read of the file" },
        };

    /// <summary>This error has no field for the name, and its text cuts a long one like every other (CAP-33).</summary>
    [Fact]
    public async Task Read_AStepTakesTooLongAndTheNameThatIsLong_IsCutInTheText()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Open);
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, new string('a', 1025), OfTest));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);

        _clock.Advance(s_limit);

        (_, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        error
            .ShouldBeOfType<TimeoutException>()
            .Message.ShouldStartWith(new string('a', 1024) + "...: Opening the file");
    }

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task Read_AStepThatTakesTooLong_EndsTheLoopAndCountsUntilItIsBack(int step, int events, string what)
    {
        using Held held = new(new Told(TwoBlocks()), (DiskStep)step);
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);

        _clock.Advance(s_limit - TimeSpan.FromTicks(1));
        _clock.Waiting.ShouldBe(1, "the limit is not over");
        _clock.Advance(TimeSpan.FromTicks(1));

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.Count.ShouldBe(events);
        error
            .ShouldBeOfType<TimeoutException>()
            .Message.ShouldBe($"{Name}: {what} took longer than the limit of 00:00:30.");
        _pending.Count.ShouldBe(1);
        held.Open.ShouldBe((DiskStep)step == DiskStep.Open ? 0 : 1, "no file is closed under a step");
        await LeavesNothingAsync(held);
    }

    /// <summary>Whichever token it comes from, while the other one lives.</summary>
    [Theory]
    [InlineData((int)DiskStep.Open, false)]
    [InlineData((int)DiskStep.Open, true)]
    [InlineData((int)DiskStep.GetLength, false)]
    [InlineData((int)DiskStep.GetLength, true)]
    [InlineData((int)DiskStep.Read, false)]
    [InlineData((int)DiskStep.Read, true)]
    public async Task Read_ACancellationDuringAStep_EndsTheLoopAtOnce(int step, bool isOfLoop)
    {
        using Held held = new(new Told(TwoBlocks()), (DiskStep)step);
        using CancellationTokenSource cancel = new();
        using CancellationTokenSource other = new();
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(
            ReadAsync(held, isOfLoop ? other.Token : cancel.Token),
            ofLoop: isOfLoop ? cancel : other
        );
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);

        await cancel.CancelAsync();

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.ShouldBeEmpty();
        error.ShouldBeAssignableTo<OperationCanceledException>();
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    /// <summary>
    /// The program has cancelled, and before Spruit is told, the time is up: what comes out is the cancellation. A token calls what was
    /// registered last first, so here the callback of the test holds up all others, until the loop has ended.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_CancelledAsTheTimeIsUp_EndsWithTheCancellation(bool isOfLoop)
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Read);
        using CancellationTokenSource cancel = new();
        using CancellationTokenSource other = new();
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(
            ReadAsync(held, isOfLoop ? other.Token : cancel.Token),
            ofLoop: isOfLoop ? cancel : other
        );
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);
        bool hasEnded = false;
        await using CancellationTokenRegistration last = cancel.Token.Register(() =>
        {
            _clock.Advance(s_limit);
            hasEnded = ((IAsyncResult)loop).AsyncWaitHandle.WaitOne(s_longEnough);
        });

        await cancel.CancelAsync();

        (_, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        hasEnded.ShouldBeTrue("the time was up first");
        error.ShouldBeAssignableTo<OperationCanceledException>();
        ((OperationCanceledException)error!).CancellationToken.ShouldBe(cancel.Token);
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    /// <summary>What looks like damage can come from the change, whichever way the length went.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Read_AFaultInAFileOfAnotherLength_IsTheChange(int growth)
    {
        (Told damaged, _) = Ending("fault");
        using Held held = new(new Told(damaged.File) { Growth = growth });

        (List<long> numbers, Exception? error) = await RunAsync(ReadAsync(held, OfTest));

        numbers.ShouldBe([1]);
        error.ShouldBeOfType<IOException>().Message.ShouldBe(FileWindow.Changed().Message);
    }

    /// <summary>Bringing the next block can take a while, so the memory of the last one's events is free before that.</summary>
    [Fact]
    public async Task ReadBlock_AsItReadsTheNextOne_HasLetGoOfTheLastEvents()
    {
        Told told = new(TwoBlocks());
        AsyncFileReader<ToldDisk> reader = new(
            new ToldDisk(told),
            Name,
            CaptureLimits.Default,
            new StepLimit(s_limit, _clock),
            _pending,
            TokensOf(OfTest)
        );
        List<bool> isThere = [];

        await InTimeAsync(async () =>
        {
            try
            {
                await reader.OpenAsync();
                (await reader.ReadBlockAsync()).ShouldBeTrue();
                WeakReference body = FirstBody(reader);
                told.BeforeRead = () =>
                {
                    GC.Collect();
                    isThere.Add(body.IsAlive);
                };
                (await reader.ReadBlockAsync()).ShouldBeTrue();
                reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(2);
            }
            finally
            {
                await reader.CloseAsync();
            }
        });

        isThere.ShouldNotBeEmpty();
        isThere.ShouldAllBe(isAlive => !isAlive);
    }

    /// <summary>In a method of its own, so that nothing on the stack holds the event.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FirstBody(AsyncFileReader<ToldDisk> reader) => new(reader.Events[0]);

    /// <summary>The first block is there as a whole when the read for the second one hangs.</summary>
    [Fact]
    public async Task Read_AReadThatHangsForTheSecondBlock_GivesTheFirstOneBefore()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Read, number: 2);
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);

        _clock.Advance(s_limit);

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.ShouldBe([1]);
        error.ShouldBeOfType<TimeoutException>();
        await LeavesNothingAsync(held);
    }

    /// <summary>A token that comes with the loop counts as the call's own does.</summary>
    [Fact]
    public async Task Read_ACancellationBetweenBlocks_EndsTheLoopBeforeTheNextOne()
    {
        byte[] small = FileOf(
            Block(2, [.. StoredEvents.Record(StoredEvents.Sample(1)), .. StoredEvents.Record(StoredEvents.Sample(2))]),
            Block(1, StoredEvents.Record(StoredEvents.Sample(3)))
        );
        using Held held = new(new Told(small));
        using CancellationTokenSource cancel = new();

        (List<long> numbers, Exception? error) = await RunAsync(
            ReadAsync(held, OfTest),
            ofLoop: cancel,
            afterEach: cancel.CancelAsync
        );

        error.ShouldBeAssignableTo<OperationCanceledException>();
        numbers.ShouldBe([1, 2], "the first block, and all of it");
        held.Told.Reads.Count.ShouldBe(1, "all bytes were there");
        await LeavesNothingAsync(held);
    }

    /// <summary>
    /// After a fault, Spruit asks for the file's length again. If that hangs, nobody can say whether the fault is damage or a file
    /// that has changed, so it is not the error that comes out.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Read_AFaultWhoseFileDoesNotAnswer_EndsWithTheTimeOrTheCancellation(bool cancels, bool inHeader)
    {
        Told told = inHeader
            ? new Told([.. TwoBlocks().Select((one, place) => place == 0 ? (byte)0 : one)])
            : Ending("fault").Told;
        using Held held = new(told, DiskStep.GetLength, number: 2);
        using CancellationTokenSource cancel = new();
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, cancel.Token));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);

        if (cancels)
        {
            await cancel.CancelAsync();
        }
        else
        {
            _clock.Advance(s_limit);
        }

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.ShouldBe(inHeader ? [] : [1]);
        if (cancels)
        {
            error.ShouldBeAssignableTo<OperationCanceledException>();
        }
        else
        {
            error
                .ShouldBeOfType<TimeoutException>()
                .Message.ShouldBe($"{Name}: Asking for the length of the file took longer than the limit of 00:00:30.");
        }
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    /// <summary>The disk's answer counts, and not the fault.</summary>
    [Fact]
    public async Task Read_AFaultWhoseFileGivesNoLength_EndsWithThatError()
    {
        (Told told, _) = Ending("fault");
        told.BeforeRead = () => told.Length = null;
        using Held held = new(told);

        (List<long> numbers, Exception? error) = await RunAsync(ReadAsync(held, OfTest));

        numbers.ShouldBe([1]);
        error.ShouldBeOfType<IOException>().Message.ShouldBe(Told.LengthFails);
        told.Lengths.ShouldBe(2);
        await LeavesNothingAsync(held);
    }

    /// <summary>
    /// The program cancels as it gets the event before the fault, so the length is not asked for again, nor anything made for that.
    /// It counts from the moment of the cancellation: the callback of the test holds up what the token would tell anybody else.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ACancellationBeforeTheFaultIsConfirmed_EndsWithTheCancellation(bool isOfLoop)
    {
        StoredEvent bad = StoredEvents.Sample(2);
        bad.Offset = string.Empty;
        using Held held = new(
            new Told(FileOf(Block(2, [.. StoredEvents.Record(StoredEvents.Sample(1)), .. StoredEvents.Record(bad)])))
        );
        (_, Exception? fault) = await RunAsync(ReadAsync(held, OfTest));
        fault.ShouldBeOfType<CaptureFormatException>("without a cancellation");
        held.Told.Lengths = 0;
        using CancellationTokenSource cancel = new();
        using CancellationTokenSource other = new();
        using ManualResetEventSlim hasEnded = new();
        CancellationTokenRegistration last = default;
        Task cancelling = Task.CompletedTask;
        int made = 0;

        (List<long> numbers, Exception? error) = await RunAsync(
            ReadAsync(held, isOfLoop ? other.Token : cancel.Token),
            ofLoop: isOfLoop ? cancel : other,
            afterEach: async () =>
            {
                last = cancel.Token.Register(() => hasEnded.Wait(s_longEnough));
                cancelling = cancel.CancelAsync();
                await UntilAsync(() => cancel.IsCancellationRequested);
                made = _clock.Made;
            }
        );

        int madeAtEnd = _clock.Made;
        hasEnded.Set();
        await cancelling.WaitAsync(s_longEnough, OfTest);
        await last.DisposeAsync();
        numbers.ShouldBe([1]);
        error.ShouldBeAssignableTo<OperationCanceledException>();
        held.Told.Lengths.ShouldBe(1, "only the first question");
        madeAtEnd.ShouldBe(made, "no wait, not for the closing either");
        await LeavesNothingAsync(held);
    }

    /// <summary>The read comes back after its limit, and then the closing hangs. It is one loop all the time.</summary>
    [Fact]
    public async Task Read_AReadThatComesBackLateAndAClosingThatHangs_CountOnce()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Read) { ClosingHangs = true };
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);
        _clock.Advance(s_limit);
        await loop.WaitAsync(s_longEnough, OfTest);
        _pending.Count.ShouldBe(1);

        held.LetGo();
        await held.ClosingReached.Task.WaitAsync(s_longEnough, OfTest);

        _pending.Count.ShouldBe(1);
        held.LetClose();
        await LeavesNothingAsync(held);
    }

    /// <summary>How a loop can end by itself or be left, and the error that it ends with.</summary>
    public static TheoryData<string, string?> Ends =>
        new()
        {
            { "end", null },
            { "left", null },
            { "fault", nameof(CaptureFormatException) },
            { "failure", nameof(IOException) },
        };

    private static (Told Told, int LeaveAfter) Ending(string how)
    {
        byte[] file = TwoBlocks();
        return how switch
        {
            "end" => (new Told(file), int.MaxValue),
            "left" => (new Told(file), 1),
            "fault" => (new Told([.. file[..^1], (byte)(file[^1] ^ 1)]), int.MaxValue),
            _ => (new Told(file) { FailsFrom = 100_000 }, int.MaxValue),
        };
    }

    [Theory]
    [MemberData(nameof(Ends))]
    public async Task Read_HoweverTheLoopEnds_ItWaitsUntilTheFileIsClosed(string how, string? expected)
    {
        (Told told, int leaveAfter) = Ending(how);
        using Held held = new(told, DiskStep.Close);

        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest), leaveAfter);
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);
        loop.IsCompleted.ShouldBeFalse();
        _pending.Count.ShouldBe(0, "the loop has not ended");
        held.LetGo();

        (_, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        (error?.GetType().Name).ShouldBe(expected);
        (error is null).ShouldBe(expected is null);
        held.Open.ShouldBe(0);
        _pending.Count.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Ends))]
    public async Task Read_AClosingThatTakesTooLong_ChangesNothingAndCounts(string how, string? expected)
    {
        (Told told, int leaveAfter) = Ending(how);
        using Held held = new(told, DiskStep.Close);
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest), leaveAfter);
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Waiting.ShouldBe(1);

        _clock.Advance(s_limit);

        (_, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        (error?.GetType().Name).ShouldBe(expected);
        (error is null).ShouldBe(expected is null);
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    [Fact]
    public async Task Read_ACancellationDuringTheClosing_EndsTheWaitAndNothingElse()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Close);
        using CancellationTokenSource cancel = new();
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, cancel.Token));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);

        await cancel.CancelAsync();

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.ShouldBe([1, 2]);
        error.ShouldBeNull();
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    /// <summary>A program that has cancelled does not wait for the file to be closed either.</summary>
    [Fact]
    public async Task Read_AClosingAfterACancellation_IsNotWaitedFor()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Close);
        using CancellationTokenSource cancel = new();

        await RunAsync(ReadAsync(held, cancel.Token), leaveAfter: 1, afterEach: cancel.CancelAsync);

        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _pending.Count.ShouldBe(1);
        await LeavesNothingAsync(held);
    }

    [Theory]
    [InlineData(PendingReads.Most - 1, true)]
    [InlineData(PendingReads.Most, false)]
    [InlineData(PendingReads.Most + 1, false)]
    public async Task Read_WithSoManyLeftBehind_RunsOrIsRefused(int count, bool runs)
    {
        for (int number = 0; number < count; number++)
        {
            _pending.Add();
        }
        using Held held = new(new Told(TwoBlocks()));

        (List<long> numbers, Exception? error) = await RunAsync(ReadAsync(held, OfTest));

        if (runs)
        {
            error.ShouldBeNull();
            numbers.ShouldBe([1, 2]);
        }
        else
        {
            error
                .ShouldBeOfType<TooManyPendingReadsException>()
                .Message.ShouldBe(
                    $"{count} earlier reads of files have not come back from the system, or their files are not closed yet. Spruit starts no new one until fewer than 16 are left."
                );
            held.Steps.ShouldBeEmpty();
            _clock.Made.ShouldBe(0, "no thread was asked for anything, not even to close");
        }
        _pending.Count.ShouldBe(count);
    }

    [Fact]
    public async Task Read_CancelledBeforeAndTooMany_IsCancelled()
    {
        for (int number = 0; number < PendingReads.Most; number++)
        {
            _pending.Add();
        }
        using Held held = new(new Told(TwoBlocks()));

        (_, Exception? error) = await RunAsync(ReadAsync(held, new CancellationToken(canceled: true)));

        error.ShouldBeAssignableTo<OperationCanceledException>();
        held.Steps.ShouldBeEmpty();
    }

    /// <summary>
    /// A step that hangs must hold no thread that the program needs. But it has to see what flows with the caller: on Windows, a user
    /// on whose behalf the program acts for a while is a part of that.
    /// </summary>
    [Fact]
    public async Task Read_AllSteps_RunOnOneThreadOfTheirOwn()
    {
        AsyncLocal<string?> flows = new() { Value = "the caller's" };
        List<string?> seen = [];
        using Held held = new(new Told(TwoBlocks())) { BeforeStep = () => seen.Add(flows.Value) };

        (_, Exception? error) = await RunAsync(ReadAsync(held, OfTest));

        error.ShouldBeNull();
        held.Steps.Select(one => one.Step)
            .Distinct()
            .ShouldBe([DiskStep.Open, DiskStep.GetLength, DiskStep.Read, DiskStep.Close]);
        held.Steps.Select(one => one.Thread).Distinct().ShouldHaveSingleItem();
        held.Steps.ShouldAllBe(one => one.IsOwn);
        seen.ShouldNotBeEmpty();
        seen.ShouldAllBe(value => value == "the caller's");
        flows.Value.ShouldBe("the caller's");
    }

    /// <summary>
    /// What a program does with an event must not hold up the disk's thread, nor run on it. What follows here would run on the thread
    /// that answers, if the wait let it.
    /// </summary>
    [Fact]
    public async Task Settled_WhatFollows_RunsOnAnotherThread()
    {
        using StepWait wait = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        wait.Begin();
        Task<Thread> after = wait.Settled.ContinueWith(
            _ => Thread.CurrentThread,
            OfTest,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        Thread disk = new(() => wait.Answer(new DiskResult(StepEnd.Answered)));

        disk.Start();

        (await after.WaitAsync(s_longEnough, OfTest)).ShouldNotBeSameAs(disk);
        disk.Join();
    }

    /// <summary>The disk's answer has come, and the loop has not gone on yet as the time is up and the program cancels.</summary>
    [Fact]
    public async Task Settled_AnAnswerThatCameFirst_Counts()
    {
        using CancellationTokenSource cancel = new();
        using StepWait wait = new(new StepLimit(s_limit, _clock), TokensOf(cancel.Token));
        wait.Begin();

        wait.Answer(new DiskResult(StepEnd.Answered, 5));
        _clock.Advance(s_limit);
        await cancel.CancelAsync();

        (await wait.Settled).ShouldBe(new DiskResult(StepEnd.Answered, 5));
    }

    [Fact]
    public void Settled_ALimitBelowAMillisecond_IsNotOverAtOnce()
    {
        using StepWait wait = new(new StepLimit(TimeSpan.FromTicks(1), _clock), TokensOf(OfTest));
        wait.Begin();

        _clock.Advance(TimeSpan.FromTicks(1));
        wait.Settled.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        wait.Settled.IsCompleted.ShouldBeTrue();
    }

    /// <summary>The wait for the closing can end just before the thread is through. Then nothing is left that could be counted.</summary>
    [Fact]
    public async Task Leave_AfterTheThreadIsThrough_CountsNothing()
    {
        using Held held = new(new Told([]));
        DiskThread<HeldDisk> thread = new(new HeldDisk(held), _pending);
        using StepWait wait = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        wait.Begin();
        thread.Ask(DiskStep.Close, wait);
        await wait.Settled.WaitAsync(s_longEnough, OfTest);

        thread.Leave();

        _pending.Count.ShouldBe(0);
    }

    /// <summary>The system has answered, so nothing hangs, and an exception on the disk's thread would end the program.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_AClosingThatFails_ChangesNothingAndCountsNoMore(bool hasLeft)
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Close) { ClosingFails = true };
        Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest));
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        if (hasLeft)
        {
            _clock.Advance(s_limit);
            await loop.WaitAsync(s_longEnough, OfTest);
            _pending.Count.ShouldBe(1);
        }

        held.LetGo();

        (List<long> numbers, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
        numbers.ShouldBe([1, 2]);
        error.ShouldBeNull();
        await LeavesNothingAsync(held);
    }

    /// <summary>The thread must not wait for ever for a loop that had no memory to ask for the closing.</summary>
    [Fact]
    public async Task Read_NoMemoryToAskForTheClosing_ClosesTheFile()
    {
        using Held first = new(new Told(TwoBlocks()));
        await RunAsync(ReadAsync(first, OfTest));
        _clock.FailsAt = 2 * _clock.Made;
        using Held held = new(new Told(TwoBlocks()));

        (List<long> numbers, Exception? error) = await RunAsync(ReadAsync(held, OfTest));

        numbers.ShouldBe([1, 2]);
        error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe(SetClock.NoTimer);
        await LeavesNothingAsync(held);
        held.Steps[^1].Step.ShouldBe(DiskStep.Close);
    }

    /// <summary>
    /// A method can end without its step, if memory is lacking just as it begins to wait: the step and the method that asked for it go on behind it. Here nobody waits
    /// for the opening from the beginning, which is the same for the reader. The closing has its limit all the same.
    /// </summary>
    [Theory]
    [InlineData((int)DiskStep.Open, false)]
    [InlineData((int)DiskStep.Open, true)]
    [InlineData((int)DiskStep.GetLength, false)]
    [InlineData((int)DiskStep.GetLength, true)]
    [InlineData((int)DiskStep.Read, false)]
    [InlineData((int)DiskStep.Read, true)]
    public async Task Close_WhileAStepIsUnderWay_WaitsForBothUpToTheLimit(int step, bool takesTooLong)
    {
        using Held held = new(new Told(TwoBlocks()), (DiskStep)step);
        AsyncFileReader<HeldDisk> reader = ReaderOf(held, _clock, TokensOf(OfTest));
        Task opening = reader.OpenAsync();
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);

        Task closing = reader.CloseAsync();

        closing.IsCompleted.ShouldBeFalse();
        _pending.Count.ShouldBe(0, "the loop has not ended");
        if (takesTooLong)
        {
            _clock.Advance(s_limit);
            await closing.WaitAsync(s_longEnough, OfTest);
            _pending.Count.ShouldBe(1);
        }
        held.LetGo();
        await closing.WaitAsync(s_longEnough, OfTest);
        await LeavesNothingAsync(held);
        await Record.ExceptionAsync(() => opening.WaitAsync(s_longEnough, OfTest));
        opening.IsCompleted.ShouldBeTrue("it doesn't wait for ever either");
        held.Steps.Select(one => one.Step)
            .TakeLast(2)
            .ShouldBe([(DiskStep)step, DiskStep.Close], "no other step begins after the end");
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>
    /// The time for a step is up, and the method that asked for it may not have gone on yet as the loop comes to its end. The loop waits for no closing then, as ever.
    /// </summary>
    [Fact]
    public async Task Close_RightAfterTheTimeForAStepIsUp_WaitsForNothing()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Read);
        AsyncFileReader<HeldDisk> reader = ReaderOf(held, _clock, TokensOf(OfTest));
        Task opening = reader.OpenAsync();
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        _clock.Advance(s_limit);

        Task closing = reader.CloseAsync();

        closing.IsCompletedSuccessfully.ShouldBeTrue();
        _pending.Count.ShouldBe(1);
        (await Record.ExceptionAsync(() => opening.WaitAsync(s_longEnough, OfTest))).ShouldBeOfType<TimeoutException>();
        await LeavesNothingAsync(held);
    }

    /// <summary>
    /// Memory is lacking for the wait for the closing. The clean-up stands there twice, since the second one may be passed over, and here both run: the loop counts once.
    /// </summary>
    [Fact]
    public async Task Close_NoMemoryToWaitForIt_CountsOnceUntilTheFileIsClosed()
    {
        using Held held = new(new Told(TwoBlocks())) { ClosingHangs = true };
        AsyncFileReader<HeldDisk> reader = ReaderOf(held, _clock, TokensOf(OfTest));
        await InTimeAsync(reader.OpenAsync);
        _clock.FailsAt = _clock.Made + 1;
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        _clock.OnFails = () => throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012

        (await Record.ExceptionAsync(reader.CloseAsync)).ShouldBeOfType<OutOfMemoryException>();

        await held.ClosingReached.Task.WaitAsync(s_longEnough, OfTest);
        _pending.Count.ShouldBe(1);
        held.LetClose();
        await LeavesNothingAsync(held);
    }

    /// <summary>
    /// The method goes on behind the end of the loop, asks for its next step and is refused. .NET would tell the program of a failure that nobody has looked at, so it
    /// ends as a cancelled one does.
    /// </summary>
    [Fact]
    public async Task Open_AfterTheLoopHasEnded_IsNoFailure()
    {
        using Held held = new(new Told(TwoBlocks()), DiskStep.Open);
        AsyncFileReader<HeldDisk> reader = ReaderOf(held, _clock, TokensOf(OfTest));
        Task opening = reader.OpenAsync();
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        Task closing = reader.CloseAsync();

        held.LetGo();

        await closing.WaitAsync(s_longEnough, OfTest);
        await Record.ExceptionAsync(() => opening.WaitAsync(s_longEnough, OfTest));
        opening.IsCanceled.ShouldBeTrue();
    }

    /// <summary>The thread is still in the step before, so it has not begun the one that the closing takes the place of.</summary>
    [Fact]
    public async Task Ask_ForTheClosingBeforeAStepHasBegun_BothAreAnswered()
    {
        using Held held = new(new Told([]), DiskStep.Open);
        DiskThread<HeldDisk> thread = new(new HeldDisk(held), _pending);
        using StepWait opening = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        opening.Begin();
        using StepWait passedOver = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        passedOver.Begin();
        using StepWait closing = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        closing.Begin();
        thread.Ask(DiskStep.Open, opening);
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        thread.Ask(DiskStep.GetLength, passedOver);

        thread.Ask(DiskStep.Close, closing);

        passedOver.Settled.IsCompleted.ShouldBeTrue();
        (await passedOver.Settled).End.ShouldBe(StepEnd.Refused);
        held.LetGo();
        (await opening.Settled.WaitAsync(s_longEnough, OfTest)).End.ShouldBe(StepEnd.Answered);
        (await closing.Settled.WaitAsync(s_longEnough, OfTest)).End.ShouldBe(StepEnd.Answered);
        held.Steps.Select(one => one.Step).ShouldBe([DiskStep.Open, DiskStep.Close]);
        held.Open.ShouldBe(0);
    }

    /// <summary>The method that asks can be one that nobody waits for any more. It must not take the closing's place.</summary>
    [Fact]
    public async Task Ask_ForAStepAfterTheClosing_IsRefusedAndTheClosingIsAnswered()
    {
        using Held held = new(new Told([]), DiskStep.Close);
        DiskThread<HeldDisk> thread = new(new HeldDisk(held), _pending);
        using StepWait opening = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        opening.Begin();
        using StepWait closing = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        closing.Begin();
        using StepWait late = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        late.Begin();
        thread.Ask(DiskStep.Open, opening);
        await opening.Settled.WaitAsync(s_longEnough, OfTest);
        thread.Ask(DiskStep.Close, closing);

        thread.Ask(DiskStep.GetLength, late).ShouldBeFalse();

        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        held.LetGo();
        (await closing.Settled.WaitAsync(s_longEnough, OfTest)).End.ShouldBe(StepEnd.Answered);
        held.Steps.Select(one => one.Step).ShouldBe([DiskStep.Open, DiskStep.Close]);
    }

    /// <summary>The same if the loop has left, and the thread is still in the step before.</summary>
    [Fact]
    public async Task Ask_AfterTheLoopHasLeft_IsRefusedAtOnce()
    {
        using Held held = new(new Told([]), DiskStep.Open);
        DiskThread<HeldDisk> thread = new(new HeldDisk(held), _pending);
        using StepWait opening = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        opening.Begin();
        using StepWait late = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        late.Begin();
        thread.Ask(DiskStep.Open, opening);
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        thread.Leave();

        thread.Ask(DiskStep.GetLength, late).ShouldBeFalse();

        await LeavesNothingAsync(held);
    }

    /// <summary>Memory can be lacking for the timer. Nothing may hold the wait after that, and the program's token least of all, since it can live long.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_NoMemoryForTheTimerOfAWait_TheTokenHoldsNothing(bool isOfLoop)
    {
        using CancellationTokenSource lives = new();
        using Held held = new(new Told(TwoBlocks()));

        WeakReference clock = await ClockOfAFailedOpeningAsync(
            held,
            isOfLoop ? new LoopTokens(CancellationToken.None, lives.Token) : TokensOf(lives.Token)
        );

        await UntilAsync(() =>
        {
            GC.Collect();
            return !clock.IsAlive;
        });
        lives.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary>In a method of its own, and off the thread of the test, so that nothing on its stack holds the clock. The wait does, so the clock goes with it.</summary>
    private async Task<WeakReference> ClockOfAFailedOpeningAsync(Held held, LoopTokens tokens)
    {
        await Task.Yield();
        SetClock clock = new() { FailsAt = 1 };
        AsyncFileReader<HeldDisk> reader = ReaderOf(held, clock, tokens);
        (await Record.ExceptionAsync(reader.OpenAsync))
            .ShouldBeOfType<InvalidOperationException>()
            .Message.ShouldBe(SetClock.NoTimer);
        await reader.CloseAsync();
        return new WeakReference(clock);
    }

    private AsyncFileReader<HeldDisk> ReaderOf(Held held, SetClock clock, LoopTokens tokens) =>
        new(new HeldDisk(held), Name, CaptureLimits.Default, new StepLimit(s_limit, clock), _pending, tokens);

    /// <summary>Each loop over the same call has its own place in the file, and its own token.</summary>
    [Fact]
    public async Task Read_TwoLoopsOverOneCall_DoNotDisturbEachOther()
    {
        using Held held = new(new Told(TwoBlocks()));
        using CancellationTokenSource cancel = new();
        IAsyncEnumerable<EventHubsEvent> events = ReadAsync(held, OfTest);
        await InTimeAsync(async () =>
        {
            await using IAsyncEnumerator<EventHubsEvent> one = events.GetAsyncEnumerator(cancel.Token);
            await using IAsyncEnumerator<EventHubsEvent> other = events.GetAsyncEnumerator(OfTest);
            (await one.MoveNextAsync()).ShouldBeTrue();
            (await other.MoveNextAsync()).ShouldBeTrue();

            await cancel.CancelAsync();

            (
                await Record.ExceptionAsync(async () => await one.MoveNextAsync())
            ).ShouldBeAssignableTo<OperationCanceledException>();
            other.Current.SequenceNumber.ShouldBe(1);
            (await other.MoveNextAsync()).ShouldBeTrue();
            other.Current.SequenceNumber.ShouldBe(2);
            (await other.MoveNextAsync()).ShouldBeFalse();
        });
    }

    /// <summary>
    /// A loop can ask for a step, and leave or see the end of its wait before the thread has begun it. Here the thread is still in the
    /// step before, so that this is certain.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ask_ForAStepThatNobodyWaitsForAnyMore_ItNeverBegins(bool leaves)
    {
        using Held held = new(new Told([]), DiskStep.Open);
        DiskThread<HeldDisk> thread = new(new HeldDisk(held), _pending);
        using StepWait first = new(new StepLimit(s_limit, _clock), TokensOf(OfTest));
        first.Begin();
        using CancellationTokenSource cancel = new();
        using StepWait second = new(new StepLimit(s_limit, _clock), TokensOf(cancel.Token));
        second.Begin();
        thread.Ask(DiskStep.Open, first);
        await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
        thread.Ask(DiskStep.GetLength, second);

        if (leaves)
        {
            thread.Leave();
            second.Settled.IsCompleted.ShouldBeTrue("the step before can hang for any time");
        }
        else
        {
            await cancel.CancelAsync();
        }

        held.LetGo();
        await UntilAsync(() => held.Closed == 1);
        await LeavesNothingAsync(held);
        held.Steps.Select(one => one.Step).ShouldBe([DiskStep.Open, DiskStep.Close]);
        thread.Ask(DiskStep.Close, first).ShouldBeFalse("the thread has ended, and nobody would answer");
        // Whoever still waits for it hears of that.
        (await second.Settled.WaitAsync(s_longEnough, OfTest)).End.ShouldBe(
            leaves ? StepEnd.Refused : StepEnd.Cancelled
        );
    }

    /// <summary>
    /// The time is up in the moment in which the step comes back. Whichever is first, the file is closed and the count is right.
    /// </summary>
    [Theory]
    [InlineData((int)DiskStep.Read)]
    [InlineData((int)DiskStep.Close)]
    public async Task Read_AStepThatComesBackAsTheTimeIsUp_LeavesNothing(int step)
    {
        for (int round = 0; round < 300; round++)
        {
            using Held held = new(new Told(TwoBlocks()), (DiskStep)step);
            Task<(List<long> Numbers, Exception? Error)> loop = RunAsync(ReadAsync(held, OfTest));
            await held.Reached.Task.WaitAsync(s_longEnough, OfTest);
            _clock.Waiting.ShouldBe(1);

            await Task.WhenAll(Task.Run(() => _clock.Advance(s_limit), OfTest), Task.Run(held.LetGo, OfTest));

            (_, Exception? error) = await loop.WaitAsync(s_longEnough, OfTest);
            if (error is not null)
            {
                error.ShouldBeOfType<TimeoutException>();
                step.ShouldNotBe((int)DiskStep.Close, "the end of the closing's limit is no error");
            }
            await LeavesNothingAsync(held);
        }
    }

    /// <summary>Both forms of the call hand the token on. There is no such file, so a call that did not would say that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadEventsFromFileAsync_ATokenOfTheCall_Counts(bool hasLimit)
    {
        CancellationToken cancelled = new(canceled: true);
        string path = Shared("no such file");

        (_, Exception? error) = await RunAsync(
            hasLimit
                ? CaptureFile.ReadEventsFromFileAsync(path, s_limit, cancelled)
                : CaptureFile.ReadEventsFromFileAsync(path, cancelled)
        );

        error.ShouldBeAssignableTo<OperationCanceledException>();
    }

    /// <summary>The documentation says so, and no test waits that long.</summary>
    [Fact]
    public void ReadEventsFromFileAsync_WithoutALimit_TakesFiveMinutes() =>
        CaptureFile.s_stepLimit.ShouldBe(TimeSpan.FromMinutes(5));

    /// <summary>What a program gives as the limit is what each step gets.</summary>
    [Theory]
    [InlineData(7L * TimeSpan.TicksPerSecond)]
    [InlineData(-1L * TimeSpan.TicksPerMillisecond)]
    public async Task ReadEventsFromFileAsync_ALimitOfTheProgram_HoldsForEachStep(long ticks)
    {
        string file = Shared("stream/hole-between-two-blocks/blobs/events.avro");
        TimeSpan limit = TimeSpan.FromTicks(ticks);

        (_, Exception? error) = await RunAsync(CaptureFile.ReadEventsFromFileAsync(file, limit, _clock, OfTest));

        error.ShouldBeNull();
        _clock.Limits.Count.ShouldBeGreaterThanOrEqualTo(4, "to open, to ask for the length, to read and to close");
        _clock.Limits.ShouldAllBe(one => one == limit);
    }

    /// <summary>What hangs takes from the whole process. No other test class calls this, since it would be refused meanwhile.</summary>
    [Fact]
    public async Task ReadEventsFromFileAsync_AllCallsOfTheProcess_CountTogether()
    {
        for (int number = 0; number < PendingReads.Most; number++)
        {
            PendingReads.OfProcess.Add();
        }
        try
        {
            string path = Shared("stream/hole-between-two-blocks/blobs/events.avro");

            (_, Exception? error) = await RunAsync(CaptureFile.ReadEventsFromFileAsync(path, OfTest));

            error.ShouldBeOfType<TooManyPendingReadsException>();
        }
        finally
        {
            for (int number = 0; number < PendingReads.Most; number++)
            {
                PendingReads.OfProcess.Remove();
            }
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-2L * TimeSpan.TicksPerMillisecond)]
    [InlineData(4_294_967_295L * TimeSpan.TicksPerMillisecond)]
    public void ReadEventsFromFileAsync_ALimitThatIsNone_IsRefusedByTheCall(long ticks) =>
        Should
            .Throw<ArgumentOutOfRangeException>(() =>
                CaptureFile.ReadEventsFromFileAsync(Name, TimeSpan.FromTicks(ticks), OfTest)
            )
            .ParamName.ShouldBe("timeout");

    [Theory]
    [InlineData(-1L * TimeSpan.TicksPerMillisecond)]
    [InlineData(4_294_967_294L * TimeSpan.TicksPerMillisecond)]
    public async Task ReadEventsFromFileAsync_NoLimitOrTheLongest_Reads(long ticks)
    {
        string file = Shared("stream/hole-between-two-blocks/blobs/events.avro");

        (List<long> numbers, Exception? error) = await RunAsync(
            CaptureFile.ReadEventsFromFileAsync(file, TimeSpan.FromTicks(ticks), OfTest)
        );

        error.ShouldBeNull();
        numbers.ShouldNotBeEmpty();
    }
}
