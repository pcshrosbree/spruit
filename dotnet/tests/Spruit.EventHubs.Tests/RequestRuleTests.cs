using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>
/// The files with the reader's rules use no clock and send nothing. They are told what arrived and what time it is. And only one file has a
/// client of the storage library.
/// </summary>
/// <remarks>
/// The compiler refuses such a client in every other file (<c>dotnet/src/BannedSymbols.txt</c>), but any file can make an exception for
/// itself, and the list cannot tell files with rules from others. So this looks for names. That finds what somebody writes without thinking
/// of the rule, and not every way round it. It is about requests, and not meant for code that runs for each event.
/// </remarks>
public sealed partial class RequestRuleTests
{
    /// <summary>The one file that sends requests to storage.</summary>
    private const string Sending = "Storage/StorageContainer.cs";

    /// <summary>The library's sources, copied beside the tests.</summary>
    private static readonly string s_sources = Path.Combine(AppContext.BaseDirectory, "sources");

    /// <summary>A new file with rules belongs in this list.</summary>
    private static readonly string[] s_files =
    [
        "Capture/CaptureBlocks.cs",
        "Capture/CaptureHeaderNeeds.cs",
        "Capture/CaptureLook.cs",
        "Live/HubConditions.cs",
        "Live/HubEnding.cs",
        "Live/HubFields.cs",
        "Live/HubPlace.cs",
        "Live/LiveEventReader.cs",
        "Live/LiveReading.cs",
        "Live/LiveValues.cs",
        "NameInError.cs",
        "Names/Characters.cs",
        "Names/FileName.cs",
        "Names/NameFormat.cs",
        "Names/NameMachine.cs",
        "Names/PartitionNames.cs",
        "Questions/RangeBody.cs",
        "Questions/RangeFields.cs",
        "Reading/FaultGroup.cs",
        "Reading/FileWindow.cs",
        "Reading/FilesErrors.cs",
        "Reading/FilesFailure.cs",
        "Reading/PartitionItem.cs",
        "Reading/FilesReader.cs",
        "Reading/BackwardSearches.cs",
        "Reading/CheckpointSearch.cs",
        "Reading/FilesSteps.cs",
        "Reading/Gap.cs",
        "Reading/GapReason.cs",
        "Reading/ListedFile.cs",
        "Reading/MemoryFilesReader.cs",
        "Reading/ReadState.cs",
        "Reading/Reference.cs",
        "Reading/Start.cs",
        "Reading/StartSearch.Checkpoint.cs",
        "Reading/StartSearch.cs",
        "Reading/StoredBlock.cs",
        "Reading/Unavailable.cs",
        "Reading/WaitSteps.cs",
        "Retries/Backoff.cs",
        "Retries/IRetryStrategy.cs",
        "Retries/LackOfMemory.cs",
        "Retries/RequestEnd.cs",
        "Retries/RequestResult.cs",
        "Retries/RequestSteps.cs",
        "Retries/RetryContext.cs",
        "Storage/AnswerHeaders.cs",
        "Storage/EntryAddress.cs",
        "Storage/FileStart.cs",
        "Storage/ListedBlob.cs",
        "Storage/ListingShape.cs",
        "Storage/ListingSteps.cs",
        "Storage/PartitionListing.cs",
        "Storage/RequestedWait.cs",
        "Storage/StorageFailure.cs",
        "Storage/StorageFilesFailure.cs",
        "Storage/TextStore.cs",
    ];

    /// <summary>What none of them may name: clocks, whatever waits, and whatever sends or reads.</summary>
    private static readonly string[] s_names =
    [
        "TimeProvider",
        "Stopwatch",
        "UtcNow",
        "GetUtcNow",
        "GetTimestamp",
        "GetElapsedTime",
        "ITimer",
        "Timer",
        "PeriodicTimer",
        "async",
        "await",
        "Task",
        "ValueTask",
        "Thread",
        "CancellationToken",
        "SemaphoreSlim",
        "ManualResetEventSlim",
        "WaitHandle",
        "WaitOne",
        "Monitor",
        "Sleep",
        "SpinWait",
        "HttpClient",
        "HttpMessageInvoker",
        "HttpPipeline",
        "Socket",
        "TokenCredential",
        "StorageContainer",
        "StorageSignIn",
        "Stream",
        "FileStream",
        "Directory",
        "FileInfo",
        "DirectoryInfo",
        "OpenRead",
        "OpenHandle",
        "ReadAllBytes",
        "ReadAllText",
        "RandomAccess",
        "SafeFileHandle",
        "IDisk",
        "LocalDisk",
        "LocalFileReader",
        "AsyncFileReader",
    ];

    /// <summary>A sign, a text or a comment. Whatever stands there is no use. An address in a text has two slashes, and a sign can be a quote.</summary>
    [GeneratedRegex(
        """
        '(?:[^'\\]|\\.)+'|"(?:[^"\\]|\\.)*"|//.*
        """,
        RegexOptions.IgnorePatternWhitespace,
        matchTimeoutMilliseconds: 10_000
    )]
    private static partial Regex TextOrComment { get; }

    /// <summary>A name, or a method of .NET's <c>File</c> with it: a property can have that name too, and is no such use.</summary>
    [GeneratedRegex(@"(?<![\w.])(?:System\.IO\.)?File\.\w+|\w+", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex Word { get; }

    /// <summary>The words of the code that are looked for, each with the number of its line.</summary>
    private static IEnumerable<string> Find(string code, Func<string, bool> isWanted) =>
        code.Split('\n')
            .SelectMany(
                (line, index) =>
                    Word.Matches(TextOrComment.Replace(line, " "))
                        .Select(word => word.Value)
                        .Where(isWanted)
                        .Select(word => $"{index + 1}: {word}")
            );

    private static bool IsForbidden(string word) =>
        s_names.Contains(word, StringComparer.Ordinal) || word.Contains("File.", StringComparison.Ordinal);

    /// <summary>
    /// The two methods that send one try. Whoever calls them goes round a layer that stands around the work of the whole request.
    /// </summary>
    private static bool IsOneTry(string word) => word is "ListAsync" or "PropertiesAsync";

    /// <summary>.NET's own way to send, or the method that makes it for the library: with <c>var</c>, its type stands nowhere.</summary>
    private static bool IsHttp(string word) => word is "HttpClient" or "HttpMessageInvoker" or "CreateClient";

    /// <summary>Such as <c>BlobClient</c>. Whoever has none can send nothing with the library.</summary>
    private static bool IsClient(string word) =>
        word.Contains("Blob", StringComparison.Ordinal) && word.EndsWith("Client", StringComparison.Ordinal);

    [Fact]
    public void Rules_InEachOfTheirFiles_UseNoClockAndSendNothing() =>
        s_files
            .SelectMany(file =>
                Find(File.ReadAllText(Path.Combine(s_sources, file)), IsForbidden).Select(use => $"{file}:{use}")
            )
            .ShouldBeEmpty();

    /// <summary>The files of the library in which such a word stands, in order.</summary>
    private static IEnumerable<string> FilesWith(Func<string, bool> isWanted) =>
        Directory
            .EnumerateFiles(s_sources, "*.cs", SearchOption.AllDirectories)
            .Where(file => Find(File.ReadAllText(file), isWanted).Any())
            .Select(file => Path.GetRelativePath(s_sources, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

    [Fact]
    public void Clients_OfTheStorageLibrary_AreInOneFile() => FilesWith(IsClient).ShouldBe([Sending]);

    [Fact]
    public void OneTry_OfARequest_IsSentInOneFile() => FilesWith(IsOneTry).ShouldBe([Sending]);

    /// <summary>One file makes it for storage, and the other hands it to the library. The question to the hub sends by itself, in its one file.</summary>
    [Fact]
    public void HttpClient_OfDotNet_IsInThreeFiles() =>
        FilesWith(IsHttp).ShouldBe(["Questions/HttpsQuestion.cs", "Storage/StorageConnection.cs", Sending]);

    /// <summary>A call, also the one that blocks a thread. A credential that Spruit writes itself has these methods too, but does not call them.</summary>
    [GeneratedRegex(@"\.GetToken(?:Async)?\(", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex CallOfACredential { get; }

    /// <summary>The place for tokens (decision 0118, point 1): one call in one file.</summary>
    [Fact]
    public void Credential_OfTheProgram_IsCalledInOnePlace() =>
        Directory
            .EnumerateFiles(s_sources, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file =>
                File.ReadLines(file)
                    .Where(line => CallOfACredential.IsMatch(TextOrComment.Replace(line, " ")))
                    .Select(_ => Path.GetRelativePath(s_sources, file).Replace('\\', '/'))
            )
            .ShouldBe(["Tokens/CredentialCalls.cs"]);

    [GeneratedRegex(@"\bnew StoredFile\(", RegexOptions.None, matchTimeoutMilliseconds: 10_000)]
    private static partial Regex NewStoredFile { get; }

    /// <summary>What decides whether a listed file is read makes it, and nobody goes round that.</summary>
    [Fact]
    public void StoredFile_ToRead_IsMadeInOnePlace() =>
        Directory
            .EnumerateFiles(s_sources, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file =>
                File.ReadLines(file)
                    .Where(line => NewStoredFile.IsMatch(TextOrComment.Replace(line, " ")))
                    .Select(_ => Path.GetRelativePath(s_sources, file).Replace('\\', '/'))
            )
            .ShouldBe(["Storage/FileStart.cs"]);

    public static TheoryData<string> Names() => [.. s_names];

    [Theory]
    [MemberData(nameof(Names))]
    public void Find_EachForbiddenName_IsFound(string name) =>
        Find($"\nreturn a.{name}<int>();", IsForbidden).ShouldBe([$"2: {name}"]);

    [Theory]
    [InlineData("BlobClient")]
    [InlineData("BlobContainerClient")]
    [InlineData("BlobServiceClient")]
    [InlineData("AppendBlobClient")]
    [InlineData("BlobBaseClient")]
    [InlineData("BlobLeaseClient")]
    [InlineData("BlockBlobClient")]
    [InlineData("PageBlobClient")]
    public void Find_EachClient_IsFound(string name) => Find($"new {name}(address)", IsClient).ShouldBe([$"1: {name}"]);

    [Theory]
    [InlineData("// Task")]
    [InlineData("int a = 1; // Task")]
    [InlineData("string a = \"a Task\";")]
    [InlineData("string a = \"\\\"Task\\\"\";")]
    [InlineData("int multiTasking = 1;")]
    [InlineData("BlobClientOptions options;")]
    [InlineData("return File is null ? NameKind.File.ToString() : null;")]
    public void Find_CommentTextOrPartOfAName_IsNoUse(string code) =>
        Find(code, word => IsForbidden(word) || IsClient(word)).ShouldBeEmpty();

    [Theory]
    [InlineData("File.Exists")]
    [InlineData("System.IO.File.Exists")]
    public void Find_CallOfDotNetsFile_IsFound(string call) =>
        Find($"if ({call}(path))", IsForbidden).ShouldBe([$"1: {call}"]);

    /// <summary>What looks like the end of a line or of a text is none.</summary>
    [Theory]
    [InlineData("Get(\"https://example\", TimeProvider.System);")]
    [InlineData("Get('\"', TimeProvider.System, '\"');")]
    [InlineData("Get(\"\\\\\", TimeProvider.System, \"\");")]
    public void Find_UseBetweenTexts_IsFound(string code) => Find(code, IsForbidden).ShouldBe(["1: TimeProvider"]);
}
