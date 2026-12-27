using System.Diagnostics;
using System.Text;
using Shouldly;
using Xunit;

namespace Spruit.Samples.Tests;

/// <summary>
/// Runs samples as the documentation site tells a reader to, each as a program of its own, and compares what it prints with the
/// output on its page. The comparisons with Apache's Avro library have to give the same events. There is a class for each
/// project, so that they run side by side.
/// </summary>
/// <param name="program">The project's name.</param>
/// <param name="fault">The file with what it prints about the cut file.</param>
public abstract class ProgramTests(string program, string fault)
{
    private const string Sound = "readings.avro";
    protected const string Cut = "readings-cut.avro";

    protected static readonly string s_files = Path.Combine(AppContext.BaseDirectory, "testdata", "samples");

    [Fact]
    public async Task ReadFile_SoundFile_PrintsWhatThePageShows() =>
        (await RunAsync("read-file", Sound)).ShouldBe(Expected("read-file.dotnet"));

    [Fact]
    public async Task ReadProperties_SoundFile_PrintsWhatThePageShows() =>
        (await RunAsync("read-properties", Sound)).ShouldBe(Expected("read-properties.dotnet"));

    [Fact]
    public async Task KeepGoodEvents_CutFile_PrintsWhatThePageShowsAndFails() =>
        (await RunAsync("keep-good-events", Cut, exitCode: 1)).ShouldBe(Expected(fault));

    [Fact]
    public async Task KeepGoodEvents_SoundFile_ReportsNoFault() =>
        (await RunAsync("keep-good-events", Sound)).ShouldBe("6 good events\n");

    /// <summary>What the page shows as the output: one file for both.</summary>
    protected static string Expected(string name) =>
        File.ReadAllText(Path.Combine(s_files, "expected", $"{name}.txt")).ReplaceLineEndings("\n");

    /// <summary>Runs a sample, which must report no error, and gives what it printed.</summary>
    protected async Task<string> RunAsync(string sample, string file = Sound, int exitCode = 0)
    {
        (string output, string errors) = await RunBothAsync(sample, file, exitCode);
        errors.ShouldBeEmpty();
        return output;
    }

    /// <summary>
    /// Runs a sample, which must end by itself, and gives what it wrote to its output and to its error stream. It gets a copy of
    /// the file that may only be read. A sample that asks for the right to write too then fails on every system, but not for root
    /// on Linux and macOS. With one file for all, only Windows would show that, and only if two such programs ran at the same
    /// moment.
    /// </summary>
    protected async Task<(string Output, string Errors)> RunBothAsync(string sample, string file, int exitCode = 0)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("spruit-samples-");
        FileInfo copy = new FileInfo(Path.Combine(s_files, file)).CopyTo(Path.Combine(folder.FullName, file));
        try
        {
            copy.IsReadOnly = true;
            return await RunProgramAsync(sample, copy.FullName, exitCode);
        }
        finally
        {
            // Windows deletes no file that is read-only.
            copy.IsReadOnly = false;
            folder.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Runs a sample on a path as it is, which may name no file. Without an exit code, it has to end with any other than 0: that of
    /// an exception that nothing catches depends on the system.
    /// </summary>
    protected async Task<(string Output, string Errors)> RunProgramAsync(string sample, string path, int? exitCode = 0)
    {
        ProcessStartInfo start = new("dotnet")
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, $"{program}.dll"), sample, path },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process? started = Process.Start(start);
        Process process = started.ShouldNotBeNull();
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            // After a cancellation, the program would go on with the file open.
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }

        if (exitCode is int code)
        {
            process.ExitCode.ShouldBe(code, await errors);
        }
        else
        {
            process.ExitCode.ShouldNotBe(0);
        }

        return ((await output).ReplaceLineEndings("\n"), (await errors).ReplaceLineEndings("\n"));
    }
}

/// <summary>The samples that have no comparison, or behave in a way of their own.</summary>
/// <param name="program">The project's name.</param>
public abstract class SpruitProgramTests(string program) : ProgramTests(program, "keep-good-events")
{
    [Fact]
    public async Task ReadJsonBodies_SoundFile_PrintsWhatThePageShows() =>
        (await RunAsync("read-json-bodies")).ShouldBe(Expected("read-json-bodies"));

    [Theory]
    [InlineData("\"north\"", "null   ", "Exception")]
    [InlineData(": 21.5", ":1e400", "no finite temperature")]
    public async Task ReadJsonBodies_ValueNotUsable_Fails(string value, string other, string error)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("spruit-samples-");
        try
        {
            // The file holds the bodies as they are, so a value of the same length can take the place of another.
            byte[] bytes = await File.ReadAllBytesAsync(
                Path.Combine(s_files, "readings.avro"),
                TestContext.Current.CancellationToken
            );
            other.Length.ShouldBe(value.Length);
            int at = bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(value));
            at.ShouldBeGreaterThan(0);
            Encoding.ASCII.GetBytes(other).CopyTo(bytes.AsSpan(at));
            string changed = Path.Combine(folder.FullName, "not-usable.avro");
            await File.WriteAllBytesAsync(changed, bytes, TestContext.Current.CancellationToken);

            (string output, string errors) = await RunProgramAsync("read-json-bodies", changed, exitCode: null);

            output.ShouldBeEmpty();
            errors.ShouldContain(error);
            errors.ShouldNotContain("CaptureFormatException");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadFile_CutFile_PrintsTheEventsBeforeTheFaultAndFails()
    {
        (string output, string errors) = await RunBothAsync("read-file", Cut, exitCode: 1);

        output.ShouldBe(string.Join('\n', Expected("read-file.dotnet").Split('\n')[..4]) + "\n");
        // The path before the text can be left out, for example if it has a '#'.
        errors.ShouldEndWith(
            "The block's data at byte 1120 claims 328 bytes, but 97 are left. The last event before it has the sequence number 104.\n"
        );
        errors.Count(c => c == '\n').ShouldBe(1);
    }

    [Fact]
    public async Task ReadAsynchronously_SoundFile_PrintsWhatThePageShows() =>
        (await RunAsync("read-asynchronously")).ShouldBe(Expected("read-on-another-thread"));

    [Theory]
    [InlineData(Cut, "damaged")]
    [InlineData("readings-many-notes.avro", "limit")]
    public async Task TellErrorsApart_FaultInTheFile_PrintsWhatThePageShowsAndFails(string file, string output) =>
        (await RunAsync("tell-errors-apart", file, exitCode: 1)).ShouldBe(Expected($"tell-errors-apart.{output}"));

    [Fact]
    public async Task TellErrorsApart_NoFile_PrintsWhatThePageShowsAndFails() =>
        (await RunProgramAsync("tell-errors-apart", Path.Combine(s_files, "no-such-file.avro"), exitCode: 1)).ShouldBe(
            (Expected("tell-errors-apart.no-file.dotnet"), "")
        );

    [Fact]
    public async Task TellErrorsApart_NoRightToRead_NamesTheDiskOrThePath()
    {
#pragma warning disable RS0030 // The preconditions of the test: the kind of system, and the rights of its user.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such file mode.");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "An administrator can read every file.");
#pragma warning restore RS0030
        DirectoryInfo folder = Directory.CreateTempSubdirectory("spruit-samples-");
        try
        {
            string copy = Path.Combine(folder.FullName, Cut);
            File.Copy(Path.Combine(s_files, Cut), copy);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(copy, UnixFileMode.None);
            }

            (await RunProgramAsync("tell-errors-apart", copy, exitCode: 1)).Output.ShouldStartWith(
                "the disk or the path: UnauthorizedAccessException\n"
            );
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("bad-magic.avro", "BadMagic")]
    [InlineData("codec-snappy.avro", "UnsupportedCodec")]
    [InlineData("schema-field-added.avro", "UnexpectedSchema")]
    public async Task TellErrorsApart_KindOfFileNotRead_DoesNotCallItDamaged(string file, string error) =>
        (await RunAsync("tell-errors-apart", file, exitCode: 1)).ShouldBe(
            $"not a kind of file that Spruit reads: {error}\nLook at where the file comes from. It can be sound.\n"
        );

    [Theory]
    [InlineData("sequence-number-twice.avro", "SequenceNumberNotRising")]
    [InlineData("enqueued-time-missing.avro", "EnqueuedTimeUnusable")]
    [InlineData("offset-empty.avro", "OffsetUnusable")]
    public async Task TellErrorsApart_EventNotUsable_DoesNotCallItDamaged(string file, string error) =>
        (await RunAsync("tell-errors-apart", file, exitCode: 1)).ShouldBe(
            $"an event that Spruit cannot use: {error}\nLook at where the file comes from. The events before this one are good.\n"
        );

    [Fact]
    public async Task TellErrorsApart_SoundFile_ReportsNoFault() =>
        (await RunAsync("tell-errors-apart")).ShouldBe("6 events\n");
}

public sealed class CSharpTests() : SpruitProgramTests("Spruit.Samples");

public sealed class FSharpTests() : SpruitProgramTests("Spruit.Samples.FSharp");

public sealed class CSharpAvroTests()
    : ProgramTests("Spruit.Samples.ApacheAvro", "keep-good-events.apache-avro.dotnet");

public sealed class FSharpAvroTests()
    : ProgramTests("Spruit.Samples.FSharp.ApacheAvro", "keep-good-events.apache-avro.dotnet");
