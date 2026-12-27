using Shouldly;
using Xunit;

namespace Spruit.Samples.Tests;

/// <summary>
/// The README of Spruit.EventHubs shows a program and what it prints. Nothing else compiles that code, so a change of the library could
/// make it untrue without a word.
/// </summary>
public sealed class ReadmeTests
{
    [Fact]
    public async Task Example_InTheReadme_IsTheProgramThatRuns() =>
        (await BlockAsync("csharp")).ShouldBe(
            await ReadAsync("Program.cs"),
            "change the README and samples/Spruit.Samples.Readme/Program.cs together"
        );

    [Fact]
    public async Task Example_SoundFile_PrintsWhatTheReadmeShows()
    {
        (string output, string errors) = await RunAsync("readings.avro", exitCode: 0);

        errors.ShouldBeEmpty();
        output.ShouldBe(await BlockAsync("text"));
    }

    /// <summary>The comment in the example says so.</summary>
    [Fact]
    public async Task Example_CutFile_PrintsTheEventsBeforeTheFaultAndThrows()
    {
        string shown = await BlockAsync("text");

        (string output, string errors) = await RunAsync("readings-cut.avro", exitCode: null);

        output.ShouldBe(string.Join('\n', shown.Split('\n')[..4]) + "\n");
        errors.ShouldContain("Spruit.EventHubs.CaptureFormatException");
    }

    private static Task<(string Output, string Errors)> RunAsync(string file, int? exitCode) =>
        SampleProgram.RunAsync(
            "Spruit.Samples.Readme",
            [Path.Combine(AppContext.BaseDirectory, "testdata", "samples", file)],
            exitCode
        );

    /// <summary>The README's one block of this language. It ends at a line that has the fence alone, as in Markdown.</summary>
    private static async Task<string> BlockAsync(string language)
    {
        string[] lines = (await ReadAsync("README.md")).Split('\n');
        string opening = $"```{language}";
        lines
            .Count(line => string.Equals(line, opening, StringComparison.Ordinal))
            .ShouldBe(1, $"the README has to have one block of {language}");
        int start = Array.IndexOf(lines, opening) + 1;
        int end = Array.IndexOf(lines, "```", start);
        end.ShouldBeGreaterThan(start);
        return string.Concat(lines[start..end].Select(line => $"{line}\n"));
    }

    private static async Task<string> ReadAsync(string name) =>
        (
            await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "readme", name),
                TestContext.Current.CancellationToken
            )
        ).ReplaceLineEndings("\n");
}
