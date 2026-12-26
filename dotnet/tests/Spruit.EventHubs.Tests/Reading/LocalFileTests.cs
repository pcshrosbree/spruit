using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>The read of a file on a local disk, with real files, as a program uses it.</summary>
public sealed class LocalFileTests : IDisposable
{
    /// <summary>Two blocks, with two events each.</summary>
    private const string TwoBlocks = "hole-between-two-blocks";
    private const string Changed = "The file has changed since it was opened.";
    private const string NotRegular = "The path leads to no regular file.";

    private static readonly string s_data = Path.Combine(AppContext.BaseDirectory, "testdata");
    private static readonly long[] s_numbers = [1, 2, 4, 5];

    /// <summary>Windows's error for a user who may not make a link.</summary>
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("spruit-");

    public void Dispose() => _folder.Delete(recursive: true);

    private static byte[] Case(string name) =>
        File.ReadAllBytes(Path.Combine(s_data, "stream", name, "blobs", "events.avro"));

    private string At(string name) => Path.Combine(_folder.FullName, name);

    private string Written(byte[] bytes)
    {
        string path = At("events.avro");
        File.WriteAllBytes(path, bytes);
        return path;
    }

#pragma warning disable RS0030 // The preconditions of a test: the kind of system, and the rights of its user.
    private static void SkipOnWindows(string why) => Assert.SkipWhen(OperatingSystem.IsWindows(), why);

    /// <summary>Makes a link. Windows lets only some users do that.</summary>
    private static void Link(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (IOException fault) when (OperatingSystem.IsWindows() && fault.HResult == PrivilegeNotHeld)
        {
            Assert.Skip("This user may not make a link on Windows.");
        }
    }

    private static void SkipForAnAdministrator() =>
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "An administrator can read every file.");
#pragma warning restore RS0030

    /// <summary>The file's name in an error. The folder of the tests can be one that CAP-33 leaves out.</summary>
    private static string? NameOf(string path) => CaptureFormatException.WithoutSecrets(path);

    /// <summary>The path if an exception of the disk may hold it. It holds all of it or nothing.</summary>
    private static string? WholeNameOf(string path) =>
        string.Equals(NameOf(path), path, StringComparison.Ordinal) ? path : null;

    private static Exception? ErrorOf(string path) =>
        Loop.Run(CaptureFile.ReadEventsFromFile(path), found => found.SequenceNumber).Error;

    private static long[] NumbersOf(string path) =>
        [.. CaptureFile.ReadEventsFromFile(path).Select(found => found.SequenceNumber)];

    /// <summary>CAP-35, with every file that the two languages share. The cases themselves say what is right.</summary>
    [Fact]
    public void ReadEventsFromFile_EverySharedFile_GivesWhatItGivesFromMemory()
    {
        const int AtLeast = 200;
        string[] files = Directory.GetFiles(s_data, "*.avro", SearchOption.AllDirectories);
        files.Length.ShouldBeGreaterThanOrEqualTo(AtLeast);
        foreach (string file in files)
        {
            (List<string> events, Exception? error) = Loop.Run(
                CaptureFile.ReadEvents(File.ReadAllBytes(file)),
                Loop.AllOf
            );
            (List<string> given, Exception? end) = Loop.Run(CaptureFile.ReadEventsFromFile(file), Loop.AllOf);

            given.ShouldBe(events, file);
            if (error is null)
            {
                end.ShouldBeNull(file);
                continue;
            }
            CaptureFormatException fault = end.ShouldBeOfType<CaptureFormatException>(file);
            CaptureFormatException expected = error.ShouldBeOfType<CaptureFormatException>(file);
            fault.FileName.ShouldBe(NameOf(file));
            fault.LastSequenceNumber.ShouldBe(expected.LastSequenceNumber, file);
            fault.SequenceNumber.ShouldBe(expected.SequenceNumber, file);
            string words = Pieces.Written(fault);
            words = fault.FileName is null ? words : words.Replace($"{fault.FileName}: ", "", StringComparison.Ordinal);
            words.ShouldBe(Pieces.Written(expected));
        }
    }

    [Fact]
    public void ReadEventsFromFile_NoPath_ThrowsFromTheCall()
    {
        Should.Throw<ArgumentNullException>(() => CaptureFile.ReadEventsFromFile(null!));
        Should.Throw<ArgumentException>(() => CaptureFile.ReadEventsFromFile(""));
    }

    [Fact]
    public void ReadEventsFromFile_AMissingFile_ThrowsFromTheLoop()
    {
        IEnumerable<EventHubsEvent> events = CaptureFile.ReadEventsFromFile(At("missing"));

        string? name = Should.Throw<FileNotFoundException>(() => events.Count()).FileName;
        name.ShouldBe(WholeNameOf(At("missing")));
        ErrorOf(Path.Combine(At("missing"), "events.avro")).ShouldBeOfType<DirectoryNotFoundException>();
    }

    [Fact]
    public void ReadEventsFromFile_AFolder_IsAnIOError()
    {
        ErrorOf(_folder.FullName).ShouldBeOfType<IOException>().Message.ShouldBe(NotRegular);
    }

    [Fact]
    public void ReadEventsFromFile_AnEmptyFile_IsCutShort()
    {
        string path = Written([]);

        CaptureFormatException fault = ErrorOf(path).ShouldBeOfType<CaptureFormatException>();

        fault.Error.ShouldBe(CaptureError.Truncated);
        fault.FileName.ShouldBe(NameOf(path));
    }

    /// <summary>
    /// As a program can be given a signed URL by mistake. .NET's own exceptions repeat the whole path, so others of the same
    /// kind take their place.
    /// </summary>
    [Fact]
    public void ReadEventsFromFile_APathWithAQuery_IsNotInTheError()
    {
        const string Secret = "5d0e7c41";
        string name = $"events.avro#sig={Secret}";
        List<Exception?> errors =
        [
            ErrorOf(At(name)),
            ErrorOf(Path.Combine(At(name), "events.avro")),
            ErrorOf(At(name + new string('x', 5000))),
        ];
        File.WriteAllBytes(At(name), []);
        errors.Add(ErrorOf(At(name)));

        errors.ShouldAllBe(error => error != null && !error.ToString().Contains(Secret, StringComparison.Ordinal));
        errors[0].ShouldBeOfType<FileNotFoundException>().FileName.ShouldBeNull();
        errors[1].ShouldBeOfType<DirectoryNotFoundException>();
        errors[2].ShouldBeAssignableTo<IOException>();
        errors[3].ShouldBeOfType<CaptureFormatException>().FileName.ShouldBe(NameOf(At("events.avro")));
    }

    /// <summary>
    /// CAP-33: Windows takes a path that begins like this as it stands. That is no query, so an error about the file and one of the
    /// disk name all of it.
    /// </summary>
    [Fact]
    public void ReadEventsFromFile_APathWithTheWindowsPrefix_IsNamedWhole()
    {
        string plain = At("events.avro");
#pragma warning disable RS0030 // Preconditions of the test: the kind of system, and where its temporary folder is.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere this is the name of a file.");
        Assert.SkipWhen(
            WholeNameOf(plain) is null,
            "CAP-33 leaves out this temporary folder, also without the prefix."
        );
        Assert.SkipWhen(plain.StartsWith(@"\\", StringComparison.Ordinal), "The prefix goes before a drive's letter.");
#pragma warning restore RS0030
        string path = @"\\?\" + plain;

        Exception missing = ErrorOf(path).ShouldBeOfType<FileNotFoundException>();
        File.WriteAllBytes(path, []);
        CaptureFormatException empty = ErrorOf(path).ShouldBeOfType<CaptureFormatException>();

        missing.Message.ShouldContain(path);
        empty.FileName.ShouldBe(path);
    }

    /// <summary>Made absolute, the path has lost the question mark that says that a secret can follow.</summary>
    [Fact]
    public void ReadEventsFromFile_AQueryThatTheAbsolutePathHides_IsNotInTheError()
    {
        const string Secret = "5d0e7c41";
        string path = $"{At("events.avro")}?next=/../sig={Secret}";

        Exception missing = ErrorOf(path).ShouldBeOfType<FileNotFoundException>();
        File.WriteAllBytes(At($"sig={Secret}"), []);
        CaptureFormatException empty = ErrorOf(path).ShouldBeOfType<CaptureFormatException>();

        missing.ToString().ShouldNotContain(Secret);
        empty.ToString().ShouldNotContain(Secret);
        empty.FileName.ShouldBe(NameOf(At("events.avro")));
    }

    /// <summary>
    /// The link has a harmless name, and leads to one with a secret, whose sign can be lost where the name is made absolute. No
    /// exception may name that one.
    /// </summary>
    [Theory]
    [InlineData("events.avro#sig=5d0e7c41")]
    [InlineData("events.avro#next=/../sig=5d0e7c41")]
    public void ReadEventsFromFile_ALinkToANameWithASecret_IsNotInTheError(string target)
    {
        Directory.CreateDirectory(At("events.avro#next="));
        Link(At("link"), At(target));

        FileNotFoundException missing = ErrorOf(At("link")).ShouldBeOfType<FileNotFoundException>();

        missing.ToString().ShouldNotContain("5d0e7c41");
        missing.FileName.ShouldBe(WholeNameOf(At("link")));
    }

    /// <summary>The same for a file that is there and that the program may not read.</summary>
    [Theory]
    [InlineData("events.avro#sig=5d0e7c41")]
    [InlineData("events.avro#next=/../sig=5d0e7c41")]
    public void ReadEventsFromFile_ALinkToAFileWithoutRights_HoldsNoSecret(string target)
    {
        SkipOnWindows("Windows has other rights.");
        SkipForAnAdministrator();
        Directory.CreateDirectory(At("events.avro#next="));
        File.WriteAllBytes(At(target), []);
        Link(At("link"), At(target));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(At(target), UnixFileMode.None);
        }

        ErrorOf(At("link")).ShouldBeOfType<UnauthorizedAccessException>().ToString().ShouldNotContain("5d0e7c41");
    }

    /// <summary>What is left of the name is a space, which is no path on Windows. The file itself is one like any other.</summary>
    [Fact]
    public void ReadEventsFromFile_ANameOfWhichOnlyASpaceIsLeft_IsRead()
    {
        LocalDisk disk = new(" #events.avro");

        disk.Name.ShouldBe(" ");
        File.WriteAllBytes(At(" #events.avro"), Case(TwoBlocks));
        NumbersOf(At(" #events.avro")).ShouldBe(s_numbers);
    }

    /// <summary>
    /// The writer of tar files copies what is in the file. Another program can have filled it since its length was looked at.
    /// </summary>
    [Fact]
    public void IsRegular_AFileThatHasBeenFilled_TakesNoMoreMemory()
    {
        const int Large = 50_000_000;
        string path = Written([]);
        LocalDisk.IsRegular(path).ShouldBeTrue();
        using (FileStream file = File.OpenWrite(path))
        {
            file.SetLength(Large);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        LocalDisk.IsRegular(path).ShouldBeTrue();
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(Large / 10);
    }

    /// <summary>
    /// The writer of tar files closes a file only after it has copied all of it. A file that stays open cannot be opened by one who
    /// shares it with nobody, on any system.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(100_000)]
    public void IsRegular_AFileThatHasBeenFilled_IsClosedAgain(int size)
    {
        string path = Written(new byte[size]);

        LocalDisk.IsRegular(path).ShouldBeTrue();

        Should.NotThrow(() => File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
    }

    /// <summary>No stream in memory can be as long, and the type is told all the same.</summary>
    [Fact]
    public void IsRegular_AFileOfMoreThanTwoGigabytes_IsRegular()
    {
        const long MoreThanAStreamInMemory = int.MaxValue + 1L;
        string path = Written([]);
        using (FileStream file = File.OpenWrite(path))
        {
            file.SetLength(MoreThanAStreamInMemory);
        }

        LocalDisk.IsRegular(path).ShouldBeTrue();
    }

    /// <summary>A failure while reading holds .NET's own words, with the path. The file is open for writing only, so reading it fails.</summary>
    [Theory]
    [InlineData("events.avro", true)]
    [InlineData("events.avro#sig=5d0e7c41", false)]
    public void Read_AFailure_HoldsThePathOnlyIfItMay(string name, bool isNamed)
    {
        string path = At(name);
        File.WriteAllBytes(path, [1]);
        using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Write);

        Exception error = Record.Exception(() => new LocalDisk(path).Read(file, new byte[1], 0)).ShouldNotBeNull();

        (error is IOException or UnauthorizedAccessException).ShouldBeTrue($"{error}");
        error.ToString().Contains(name, StringComparison.Ordinal).ShouldBe(isNamed && WholeNameOf(path) is not null);
    }

    /// <summary>
    /// The first block and the second one, with blocks of no events between them that take more than two reads. So the second one
    /// is read only when it is needed.
    /// </summary>
    private static (byte[] File, int Second) FarSecondBlock()
    {
        const int Between = 3 * 64 * 1024;
        byte[] file = Case(TwoBlocks);
        byte[] marker = file[^16..];
        int header = file.AsSpan().IndexOf(marker) + marker.Length;
        int first = header + file.AsSpan(header).IndexOf(marker) + marker.Length;
        byte[] empty = [0, 0, .. marker];
        byte[] between = [.. Enumerable.Repeat(empty, Between / empty.Length).SelectMany(block => block)];
        return ([.. file[..first], .. between, .. file[first..]], first + between.Length);
    }

    /// <summary>Reads the first block, changes the file, and gives the numbers of the events after that and the error.</summary>
    private (List<long> Numbers, Exception? Error) ReadOn(Action<FileStream, int> change)
    {
        (byte[] bytes, int second) = FarSecondBlock();
        string path = Written(bytes);
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEventsFromFile(path).GetEnumerator();
        events.MoveNext().ShouldBeTrue();
        events.MoveNext().ShouldBeTrue();
        events.Current.SequenceNumber.ShouldBe(2);
        using (
            FileStream writer = new(
                path,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0
            )
        )
        {
            change(writer, second);
        }
        List<long> numbers = [];
        Exception? error = Record.Exception(() =>
        {
            while (events.MoveNext())
            {
                numbers.Add(events.Current.SequenceNumber);
            }
        });
        events.MoveNext().ShouldBeFalse();
        return (numbers, error);
    }

    /// <summary>The second block says then that it has a negative number of events.</summary>
    private static void Damage(FileStream file, int second)
    {
        file.Position = second;
        file.WriteByte(1);
    }

    /// <summary>So that the tests below can fail for their change alone.</summary>
    [Fact]
    public void MoveNext_AFileThatDoesNotChange_IsReadToItsEnd()
    {
        (List<long> numbers, Exception? error) = ReadOn((_, _) => { });

        error.ShouldBeNull();
        numbers.ShouldBe([4, 5]);
    }

    /// <summary>Another thread does it, and the test has a limit, so that a loop that waits for the lost bytes fails.</summary>
    [Fact]
    public async Task MoveNext_AFileThatGotShorter_IsAnIOError()
    {
        TimeSpan longEnough = TimeSpan.FromSeconds(20);

        (List<long> numbers, Exception? error) = await Task.Run(
                () => ReadOn((file, second) => file.SetLength(second)),
                TestContext.Current.CancellationToken
            )
            .WaitAsync(longEnough, TestContext.Current.CancellationToken);

        numbers.ShouldBeEmpty();
        error.ShouldBeOfType<IOException>().Message.ShouldBe(Changed);
    }

    [Fact]
    public void MoveNext_DamageInAFileThatHasGrown_IsAnIOError()
    {
        (List<long> numbers, Exception? error) = ReadOn(
            (file, second) =>
            {
                Damage(file, second);
                file.SetLength(file.Length + 1);
            }
        );

        numbers.ShouldBeEmpty();
        error.ShouldBeOfType<IOException>().Message.ShouldBe(Changed);
    }

    [Fact]
    public void MoveNext_DamageInAFileOfTheSameLength_IsAnErrorAboutTheFile()
    {
        (List<long> numbers, Exception? error) = ReadOn(Damage);

        numbers.ShouldBeEmpty();
        CaptureFormatException fault = error.ShouldBeOfType<CaptureFormatException>();
        fault.Error.ShouldBe(CaptureError.NegativeBlockCount);
        fault.LastSequenceNumber.ShouldBe(2);
    }

    /// <summary>What was added would be damage.</summary>
    [Fact]
    public void MoveNext_AFileThatHasGrown_GivesNothingOfWhatWasAdded()
    {
        (List<long> numbers, Exception? error) = ReadOn(
            (file, _) =>
            {
                file.Position = file.Length;
                file.Write([1, 2, 3]);
            }
        );

        error.ShouldBeNull();
        numbers.ShouldBe([4, 5]);
    }

    /// <summary>The error of an event comes out after the good events before it, and the length counts that the file has then.</summary>
    [Fact]
    public void MoveNext_ABadEventInAFileThatHasGrown_IsAnIOError()
    {
        string path = Written(Case("bad-event-before-a-damaged-block"));
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEventsFromFile(path).GetEnumerator();
        events.MoveNext().ShouldBeTrue();
        File.AppendAllText(path, "more");

        Should.Throw<IOException>(() => events.MoveNext()).Message.ShouldBe(Changed);

        events.MoveNext().ShouldBeFalse();
    }

    [Fact]
    public void ReadEventsFromFile_TwoLoopsSideBySide_HaveAPlaceEach()
    {
        IEnumerable<EventHubsEvent> events = CaptureFile.ReadEventsFromFile(Written(Case(TwoBlocks)));

        events
            .Zip(events.Skip(1), (one, other) => (one.SequenceNumber, other.SequenceNumber))
            .ShouldBe([(1, 2), (2, 4), (4, 5)]);
    }

    /// <summary>In .NET, each loop opens the path again.</summary>
    [Fact]
    public void ReadEventsFromFile_AnotherFileAtThePath_IsReadByTheNextLoop()
    {
        string path = Written(Case(TwoBlocks));
        IEnumerable<EventHubsEvent> events = CaptureFile.ReadEventsFromFile(path);
        events.Count().ShouldBe(4);

        File.WriteAllBytes(At("other"), Case("damage-in-a-later-block"));
        File.Move(At("other"), path, overwrite: true);

        (List<long> numbers, Exception? error) = Loop.Run(events, found => found.SequenceNumber);
        numbers.ShouldBe([1]);
        error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.BadSyncMarker);
    }

    [Fact]
    public void ReadEventsFromFile_ALinkToAFile_IsRead()
    {
        string path = Written(Case(TwoBlocks));
        Link(At("link"), path);
        Link(At("link-to-link"), At("link"));

        NumbersOf(At("link-to-link")).ShouldBe(s_numbers);
    }

    /// <summary>
    /// The link <c>a/link</c> leads through <c>a/d</c>, which is a link to the folder <c>b/sub</c>. So the system finds
    /// <c>b/events</c>. By the text of the links alone it would be <c>a/events</c>.
    /// </summary>
    private string LinkThroughALinkedFolder()
    {
        Directory.CreateDirectory(At("a"));
        Directory.CreateDirectory(At("b/sub"));
        Link(At("a/d"), "../b/sub");
        Link(At("a/link"), "d/../events");
        return At("a/link");
    }

    /// <summary>What a call gives that could wait for a pipe if it is wrong. Another thread does it, and the test has a limit.</summary>
    private static Task<T> InTimeAsync<T>(Func<T> call) =>
        Task.Run(call, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    [Fact]
    public async Task ReadEventsFromFile_ALinkThroughALinkedFolder_ReadsWhatTheSystemOpens()
    {
        SkipOnWindows("Windows finds the end of a link by itself.");
        string link = LinkThroughALinkedFolder();
        await File.WriteAllBytesAsync(At("b/events"), Case(TwoBlocks), TestContext.Current.CancellationToken);
        // A search that ends here would refuse the file.
        LinkEndTests.MakePipe(At("a/events"));

        (await InTimeAsync(() => NumbersOf(link))).ShouldBe(s_numbers);
    }

    /// <summary>The link's own folder is given by a link to it, and the link leads out of that folder.</summary>
    [Fact]
    public void ReadEventsFromFile_ALinkInALinkedFolder_ReadsWhatTheSystemOpens()
    {
        SkipOnWindows("Windows finds the end of a link by itself.");
        Directory.CreateDirectory(At("real/deep"));
        Link(At("short"), "real/deep");
        Link(At("real/deep/link"), "../events.avro");
        File.WriteAllBytes(At("real/events.avro"), Case(TwoBlocks));

        NumbersOf(At("short/link")).ShouldBe(s_numbers);
    }

    /// <summary>The folder can be passed, and nobody may list it.</summary>
    [Fact]
    public void ReadEventsFromFile_ALinkThroughAFolderThatMayNotBeListed_IsRead()
    {
        string link = LinkThroughAFolderWith(UnixFileMode.UserExecute);

        try
        {
            NumbersOf(link).ShouldBe(s_numbers);
        }
        finally
        {
            GiveBackTheRights();
        }
    }

    [Fact]
    public void ReadEventsFromFile_ALinkThroughAFolderWithoutRights_IsAnError()
    {
        string link = LinkThroughAFolderWith(UnixFileMode.None);

        try
        {
            ErrorOf(link).ShouldBeOfType<UnauthorizedAccessException>();
        }
        finally
        {
            GiveBackTheRights();
        }
    }

    private string LinkThroughAFolderWith(UnixFileMode mode)
    {
        SkipOnWindows("Windows has other rights.");
        SkipForAnAdministrator();
        Directory.CreateDirectory(At("closed"));
        File.WriteAllBytes(At("closed/events.avro"), Case(TwoBlocks));
        Link(At("link"), "closed/events.avro");
        SetMode(mode);
        return At("link");
    }

    /// <summary>Without them the folder cannot be deleted.</summary>
    private void GiveBackTheRights() =>
        SetMode(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    private void SetMode(UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(At("closed"), mode);
        }
    }

    /// <summary>Linux follows 40 links and no more. So behind the last of them, a file is read and a pipe is still told.</summary>
    [Fact]
    public async Task ReadEventsFromFile_AsManyLinksAsTheSystemFollows_AreFollowed()
    {
#pragma warning disable RS0030 // A precondition of the test: the kind of system.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Other systems follow another number of links.");
        const int Most = 40;
        const int TooManyLinks = 40; // ELOOP, which is the same number by chance.
        await File.WriteAllBytesAsync(At("file"), Case(TwoBlocks), TestContext.Current.CancellationToken);
        LinkEndTests.MakePipe(At("pipe"));
        foreach (string end in new[] { "file", "pipe" })
        {
            Link(At($"{end}-1"), end);
            for (int number = 2; number <= Most + 1; number++)
            {
                Link(At($"{end}-{number}"), $"{end}-{number - 1}");
            }
        }

        Exception? refused = Record.Exception(() => File.OpenHandle(At($"file-{Most}")).Dispose());
        Record
            .Exception(() => File.OpenHandle(At($"file-{Most + 1}")).Dispose())
            .ShouldBeOfType<IOException>()
            .HResult.ShouldBe(TooManyLinks);
        // Any other error is a fault, and no reason to skip.
        (refused?.HResult ?? TooManyLinks).ShouldBe(TooManyLinks);
        Assert.SkipUnless(refused is null, "The temporary folder is reached by a link itself, and that counts too.");
#pragma warning restore RS0030

        (await InTimeAsync(() => NumbersOf(At($"file-{Most}")))).ShouldBe(s_numbers);
        (await InTimeAsync(() => ErrorOf(At($"file-{Most + 1}")))).ShouldBeOfType<IOException>();
        (await InTimeAsync(() => ErrorOf(At($"pipe-{Most}"))))
            .ShouldBeOfType<IOException>()
            .Message.ShouldBe(NotRegular);
    }

    /// <summary>What the system can throw as it opens a file. Each one repeats the path.</summary>
    public static TheoryData<Exception> OpeningFaults =>
        [
            new FileNotFoundException("events.avro#sig=5d0e7c41", "events.avro#sig=5d0e7c41"),
            new DirectoryNotFoundException("events.avro#sig=5d0e7c41"),
            new DriveNotFoundException("events.avro#sig=5d0e7c41"),
            new PathTooLongException("events.avro#sig=5d0e7c41"),
            new IOException("events.avro#sig=5d0e7c41", 13),
            new UnauthorizedAccessException("events.avro#sig=5d0e7c41"),
        ];

    /// <summary>One of the same kind takes its place, which a program can catch as before.</summary>
    [Theory]
    [MemberData(nameof(OpeningFaults), DisableDiscoveryEnumeration = true)]
    public void OpenRegular_AnyFaultWithAPathThatMayNotBeNamed_IsReplacedByOneOfItsKind(Exception fault)
    {
        LocalDisk disk = new(At("events.avro#sig=5d0e7c41"));

        Exception error = Record.Exception(() => disk.OpenRegular(_ => throw fault).Dispose()).ShouldNotBeNull();

        error.GetType().ShouldBe(fault.GetType());
        error.ToString().ShouldNotContain("5d0e7c41");
        error.HResult.ShouldBe(fault.HResult);
    }

    /// <summary>Another thread does it, and the test has a limit, so that a search without an end fails.</summary>
    [Fact]
    public async Task ReadEventsFromFile_LinksInACircle_AreAnIOError()
    {
        TimeSpan longEnough = TimeSpan.FromSeconds(20);
        Link(At("one"), At("other"));
        Link(At("other"), At("one"));

        Exception? error = await Task.Run(() => ErrorOf(At("one")), TestContext.Current.CancellationToken)
            .WaitAsync(longEnough, TestContext.Current.CancellationToken);

        error.ShouldBeAssignableTo<IOException>();
    }

    [Fact]
    public void ReadEventsFromFile_ALinkToNothing_IsAnIOError()
    {
        Link(At("link"), At("missing"));

        ErrorOf(At("link")).ShouldBeOfType<FileNotFoundException>().FileName.ShouldBe(WholeNameOf(At("link")));
    }

    [Fact]
    public void ReadEventsFromFile_AnOpenFileByItsNumber_IsRead()
    {
        SkipOnWindows("Windows has no such path.");
        using SafeFileHandle file = File.OpenHandle(Written(Case(TwoBlocks)));

        NumbersOf($"/dev/fd/{file.DangerousGetHandle()}").ShouldBe(s_numbers);
    }

    /// <summary>
    /// Linux gives an open file a path that is a link. If the file has been deleted, the link's text is its old name with an ending,
    /// and here a folder or a pipe has that name. The system opens the file.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadEventsFromFile_AnOpenFileThatWasDeleted_IsRead(bool isPipe)
    {
#pragma warning disable RS0030 // A precondition of the test: the kind of system.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux has such paths.");
#pragma warning restore RS0030
        string path = Written(Case(TwoBlocks));
        using SafeFileHandle file = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete
        );
        File.Delete(path);
        string another = $"{path} (deleted)";
        if (isPipe)
        {
            LinkEndTests.MakePipe(another);
        }
        else
        {
            Directory.CreateDirectory(another);
        }

        // Opening the pipe by mistake would wait for a writer, and none comes.
        string open = $"/proc/self/fd/{file.DangerousGetHandle()}";
        (await InTimeAsync(() => NumbersOf(open))).ShouldBe(s_numbers);
    }

    /// <summary>
    /// As a shell gives the output of a command to a program. The path is a link to no name that is there, and the system opens it
    /// all the same.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadEventsFromFile_APipeWithoutAName_IsAnIOErrorAndDoesNotWait(bool isTheWriterGone)
    {
        SkipOnWindows("Windows has no such path.");
        TimeSpan longEnough = TimeSpan.FromSeconds(20);
        await using AnonymousPipeServerStream pipe = new(PipeDirection.In);
        string path = $"/dev/fd/{pipe.SafePipeHandle.DangerousGetHandle()}";
        if (isTheWriterGone)
        {
            pipe.DisposeLocalCopyOfClientHandle();
        }

        Exception? error = await Task.Run(() => ErrorOf(path), TestContext.Current.CancellationToken)
            .WaitAsync(longEnough, TestContext.Current.CancellationToken);

        error.ShouldBeOfType<IOException>().Message.ShouldBe(NotRegular);
    }

    /// <summary>Opening a pipe would wait for its other end, so another thread does it, and the test has a limit.</summary>
    [Fact]
    public async Task ReadEventsFromFile_APipe_IsAnIOErrorAndDoesNotWait()
    {
        SkipOnWindows("Windows has no pipe with a path of this kind.");
        TimeSpan longEnough = TimeSpan.FromSeconds(20);
        // By the text of the links alone, this one would lead to a regular file.
        string hidden = LinkThroughALinkedFolder();
        await File.WriteAllBytesAsync(At("a/events"), Case(TwoBlocks), TestContext.Current.CancellationToken);
        // Only under /proc does this ending say that a file has been deleted.
        const string Ending = "pipe (deleted)";
        Link(At("ending"), Ending);
        using (Process made = Process.Start("mkfifo", [At("pipe"), At("b/events"), At(Ending)]))
        {
            await made.WaitForExitAsync(TestContext.Current.CancellationToken);
            made.ExitCode.ShouldBe(0);
        }
        Link(At("link"), At("pipe"));
        foreach (string path in new[] { At("pipe"), At("link"), hidden, At("ending") })
        {
            Exception? error = await Task.Run(() => ErrorOf(path), TestContext.Current.CancellationToken)
                .WaitAsync(longEnough, TestContext.Current.CancellationToken);
            error.ShouldBeOfType<IOException>().Message.ShouldBe(NotRegular);
        }
    }

    [Theory]
    [InlineData("/dev/null")]
    [InlineData("/dev/zero")]
    public void ReadEventsFromFile_ADevice_IsAnIOError(string path)
    {
        SkipOnWindows("Windows has no such path.");

        ErrorOf(path).ShouldBeOfType<IOException>().Message.ShouldBe(NotRegular);
    }

#if NET11_0_OR_GREATER
    /// <summary>The path is looked at before, and a device can take the file's place in between. Before .NET 11, that does not show.</summary>
    [Fact]
    public void OpenRegular_ADeviceThatHasTakenTheFilesPlace_IsAnIOError()
    {
        SkipOnWindows("Windows has no such path.");
        using SafeFileHandle device = File.OpenHandle("/dev/null");

#pragma warning disable IDISP005, IDISP011 // The code under test gets the handle, and has to close it.
        Should
            .Throw<IOException>(() => new LocalDisk(Written([1])).OpenRegular(_ => device))
            .Message.ShouldBe(NotRegular);
#pragma warning restore IDISP005, IDISP011

        device.IsClosed.ShouldBeTrue();
    }

    /// <summary>The system does not know the number of this handle, so it cannot say what it has opened.</summary>
    [Fact]
    public void OpenRegular_AHandleWhoseTypeCannotBeTold_IsClosed()
    {
        using SafeFileHandle unknown = new(int.MaxValue, ownsHandle: false);

        Record.Exception(() => new LocalDisk(Written([1])).OpenRegular(_ => unknown).Dispose()).ShouldNotBeNull();

        unknown.IsClosed.ShouldBeTrue();
    }
#endif

    /// <summary>The same for a pipe, on every version of .NET.</summary>
    [Fact]
    public void GetLength_APipe_IsAnIOError()
    {
        SkipOnWindows("A pipe's handle is of another kind there.");
        using AnonymousPipeServerStream pipe = new(PipeDirection.In);
        using SafeFileHandle handle = new(pipe.SafePipeHandle.DangerousGetHandle(), ownsHandle: false);

        Should.Throw<IOException>(() => new LocalDisk("/pipe").GetLength(handle)).Message.ShouldBe(NotRegular);
    }

    [Fact]
    public void ReadEventsFromFile_ASocket_IsAnIOError()
    {
        SkipOnWindows("A socket's path is another kind of thing there.");
        using Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(At("s")));

        ErrorOf(At("s")).ShouldBeAssignableTo<IOException>();
    }

    [Theory]
    [InlineData("events.avro")]
    [InlineData("events.avro?sig=5d0e7c41")]
    public void ReadEventsFromFile_NoRightToReadTheFile_IsAnError(string name)
    {
        SkipOnWindows("Windows has other rights.");
        SkipForAnAdministrator();
        File.WriteAllBytes(At(name), Case(TwoBlocks));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(At(name), UnixFileMode.None);
        }

        Exception error = ErrorOf(At(name)).ShouldBeOfType<UnauthorizedAccessException>();

        error.ToString().ShouldNotContain("5d0e7c41");
    }
}
